module Fuaran.Compute.Tests.DataFrameTests

open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.Compute.Elementary
// Phase 626: the ColExpr authoring helpers; this file is their proof of value.
open Fuaran.Compute.Syntax
open Fuaran.Compute.Tests

// ---- helpers ----

let private column name ty cells : Column = KitColumn.create name ty cells
let private tbl schema columns : Table = { Schema = schema; Columns = columns }

/// A small employees table for the verb tests.
let private people: Table =
    tbl
        [ Field.create "dept" StringType
          Field.create "name" StringType
          Field.create "salary" IntType
          Field.create "bonus" FloatType ]
        [ column "dept" StringType [ Str "eng"; Str "eng"; Str "sales"; Str "sales"; Str "eng" ]
          column "name" StringType [ Str "ana"; Str "bob"; Str "cy"; Str "dee"; Str "el" ]
          column "salary" IntType [ Int 100; Int 120; Int 90; Int 90; Null ]
          column "bonus" FloatType [ Float 1.5; Null; Float 2.0; Float 2.5; Float 0.5 ] ]

let private run pipeline = DataFrame.evalPipeline pipeline people

let private okTable =
    function
    | Ok t -> t
    | Error e -> failtestf "eval failed: %s" (DataFrame.errorString e)

let private cellsOf name t =
    Table.tryColumn name t
    |> Option.map (fun c -> (Column.toCells c))
    |> Option.defaultValue []

[<Tests>]
let tests =
    testList
        "DataFrame"
        [ testCase "Filter keeps rows whose predicate is Bool true; null/false drop"
          <| fun _ ->
              let t = run [ Filter(col "salary" .> litInt 95) ] |> okTable
              // salary > 95: 100,120 keep; 90,90 drop; null drops (null > 95 = null)
              Expect.equal (cellsOf "name" t) [ Str "ana"; Str "bob" ] "only the two >95 rows survive"

          testCase "Project keeps + renames columns in order"
          <| fun _ ->
              let t = run [ Project [ "name", "who"; "salary", "pay" ] ] |> okTable
              Expect.equal (Table.columnNames t) [ "who"; "pay" ] "projected/renamed columns"
              Expect.equal (cellsOf "pay" t) [ Int 100; Int 120; Int 90; Int 90; Null ] "values preserved"

          testCase "Derive adds a computed column; int+int stays int"
          <| fun _ ->
              let t = run [ Derive("raise", col "salary" .+ litInt 10) ] |> okTable

              Expect.equal
                  (cellsOf "raise" t)
                  [ Int 110; Int 130; Int 100; Int 100; Null ]
                  "int arithmetic + null propagation"

          testCase "coercion: int + float promotes to float"
          <| fun _ ->
              let t = run [ Derive("tot", col "salary" .+ col "bonus") ] |> okTable

              Expect.equal
                  (cellsOf "tot" t)
                  [ Float 101.5; Null; Float 92.0; Float 92.5; Null ]
                  "int+float ⇒ float, null propagates"

          testCase "Coalesce picks the first non-null"
          <| fun _ ->
              let t = run [ Derive("b2", coalesce [ col "bonus"; litFloat 0.0 ]) ] |> okTable
              Expect.equal (cellsOf "b2" t) [ Float 1.5; Float 0.0; Float 2.0; Float 2.5; Float 0.5 ] "null filled"

          testCase "Case evaluates the first true branch"
          <| fun _ ->
              let band = Case([ col "salary" .>= litInt 100, litStr "hi" ], litStr "lo")

              let t = run [ Derive("band", band) ] |> okTable

              Expect.equal
                  (cellsOf "band" t)
                  [ Str "hi"; Str "hi"; Str "lo"; Str "lo"; Str "lo" ]
                  "null salary → else (lo)"

          testCase "GroupBy with the aggregate suite, groups in first-appearance order"
          <| fun _ ->
              let t =
                  run
                      [ GroupBy(
                            [ "dept" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "salary"
                                Weight = None }
                              { Name = "total"
                                Fn = Sum
                                Of = "salary"
                                Weight = None }
                              { Name = "avg"
                                Fn = Mean
                                Of = "salary"
                                Weight = None }
                              { Name = "top"
                                Fn = Max
                                Of = "salary"
                                Weight = None } ]
                        ) ]
                  |> okTable

              Expect.equal (cellsOf "dept" t) [ Str "eng"; Str "sales" ] "groups in first-appearance order"
              Expect.equal (cellsOf "n" t) [ Int 2; Int 2 ] "Count counts non-null (eng has a null salary)"
              Expect.equal (cellsOf "total" t) [ Int 220; Int 180 ] "Sum keeps int type, skips null"
              Expect.equal (cellsOf "avg" t) [ Float 110.0; Float 90.0 ] "Mean is float over present values"
              Expect.equal (cellsOf "top" t) [ Int 120; Int 90 ] "Max keeps source type"

          testCase "Sort places nulls last regardless of direction; stable"
          <| fun _ ->
              let asc = run [ Transform.sortBy [ "salary", Asc ] ] |> okTable

              Expect.equal
                  (cellsOf "salary" asc)
                  [ Int 90; Int 90; Int 100; Int 120; Null ]
                  "asc, nulls last, stable ties"

              let desc = run [ Transform.sortBy [ "salary", Desc ] ] |> okTable
              Expect.equal (cellsOf "salary" desc) [ Int 120; Int 100; Int 90; Int 90; Null ] "desc, nulls still last"

          // Phase 412 — a misspelled key used to be dropped, returning the input order as if sorted.
          testCase "A sort key that names no column is refused, like every other verb's unknown column"
          <| fun _ ->
              let refused pipeline what =
                  match run pipeline with
                  | Error(UnknownColumn("salry", available)) ->
                      Expect.equal
                          available
                          [ "dept"; "name"; "salary"; "bonus" ]
                          (what + ": names the columns there are")
                  | other -> failtestf "%s: a misspelled sort key must refuse by name, got %A" what other

              refused [ Transform.sortBy [ "salry", Asc ] ] "a sort"
              refused [ Transform.sortBy [ "dept", Asc; "salry", Desc ] ] "a second key"
              // The fused sort-then-limit (the planner's top-n) refuses the same way.
              refused [ Transform.sortBy [ "salry", Asc ]; Transform.limit 2 0 ] "a sort then a limit"

              // A `Window`'s ordering takes its keys from the pipeline too.
              let spec =
                  { PartitionBy = [ "dept" ]
                    OrderBy = [ "salry", Asc ]
                    Fn = RowNumber
                    Of = "salary"
                    As = "rn" }

              refused [ Window spec ] "a window's order key"

              // The planner's totality verdict agrees: a sort whose key the schema lacks is not total.
              Expect.isFalse
                  (Plan.isTotal people.Schema (Transform.sortBy [ "salry", Asc ]))
                  "an unknown key is not total"

              Expect.isTrue (Plan.isTotal people.Schema (Transform.sortBy [ "salary", Asc ])) "a known one is"

              // The incremental seam primes through the same steps, so it refuses the same way.
              for pipeline in [ [ Transform.sortBy [ "salry", Asc ] ]; [ Window spec ] ] do
                  match
                      Incremental.prime DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") pipeline people
                  with
                  | Error(UnknownColumn("salry", _)) -> ()
                  | Error e -> failtestf "%A: the incremental prime refused with another error: %A" pipeline e
                  | Ok _ -> failtestf "%A: the incremental prime accepted a misspelled key" pipeline

          // Phase 441 — a misspelled partition key used to be dropped, so the window partitioned by
          // nothing and answered a plausible wrong column.
          testCase "A partition key that names no column is refused, like a sort key"
          <| fun _ ->
              let spec =
                  { PartitionBy = [ "dpt" ]
                    OrderBy = [ "salary", Asc ]
                    Fn = RowNumber
                    Of = "salary"
                    As = "rn" }

              let refusedAs (name: string) (what: string) (r: Result<unit, EvalError>) =
                  match r with
                  | Error(UnknownColumn(n, available)) when n = name ->
                      Expect.equal
                          available
                          [ "dept"; "name"; "salary"; "bonus" ]
                          (what + ": names the columns there are")
                  | other -> failtestf "%s: an unknown window key must refuse by name (%s), got %A" what name other

              let refused = refusedAs "dpt"
              let window s = run [ Window s ] |> Result.map ignore

              refused "the evaluator" (window spec)

              refused
                  "a second partition key"
                  (window
                      { spec with
                          PartitionBy = [ "dept"; "dpt" ] })

              // Before any row is read: a source with no rows refuses as one with rows does.
              let empty =
                  { people with
                      Columns = people.Columns |> List.map (fun c -> column c.Name c.Type []) }

              refused "over no rows" (DataFrame.evalPipeline [ Window spec ] empty |> Result.map ignore)

              // The public row form refuses the same way.
              let rows =
                  [ for i in 0 .. Table.rowCount people - 1 ->
                        people.Columns |> List.map (fun c -> List.item i (Column.toCells c)) ]

              refused "the row form" (DataFrame.windowStep people.Schema rows spec |> Result.map ignore)

              // The incremental seam primes through the same check, both entry points.
              for f in [ RowNumber; CumulSum; Lag ] do
                  let s = { spec with Fn = f }

                  refused
                      (sprintf "the incremental prime (%A)" f)
                      (Incremental.prime DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") [ Window s ] people
                       |> Result.map ignore)

                  refused
                      (sprintf "the prepared incremental prime (%A)" f)
                      (Incremental.primePrepared
                          DataFrame.noResolve
                          Map.empty
                          (RowIdentity.byColumn "name")
                          [ Window s ]
                          (DataFrame.prepare people)
                       |> Result.map ignore)

              // One resolution, in the spec's order: the partition keys, then the order keys; the
              // window's own `Of` check still comes before either.
              refused "a partition key ahead of an order key" (window { spec with OrderBy = [ "salry", Asc ] })

              refusedAs
                  "salry"
                  "an order key, partition keys known"
                  (window
                      { spec with
                          PartitionBy = [ "dept" ]
                          OrderBy = [ "salry", Asc ] })

              refusedAs "sal" "the read column first" (window { spec with Fn = CumulSum; Of = "sal" })

              // The planner's totality verdict agrees: a window is never total, so none is reordered
              // or pruned across, and an unknown key leaves it so.
              Expect.isFalse (Plan.isTotal people.Schema (Window spec)) "a window over an unknown key is not total"

          // Phase 450 — a window whose `As` named an existing column appended a second column of
          // that name, which re-entered by name as the first of the two (D25). It is refused now.
          testCase "A window output that names an existing column is refused, naming the column"
          <| fun _ ->
              let spec =
                  { PartitionBy = [ "dept" ]
                    OrderBy = [ "salary", Asc ]
                    Fn = RowNumber
                    Of = "salary"
                    As = "salary" }

              let refusedAs (name: string) (what: string) (r: Result<unit, EvalError>) =
                  match r with
                  | Error(TypeError detail) ->
                      Expect.stringContains detail ("window output '" + name + "'") (what + ": the column is named")
                  | other -> failtestf "%s: a window output naming an existing column must refuse, got %A" what other

              let refused = refusedAs "salary"

              let window s = run [ Window s ] |> Result.map ignore

              // Every function family: the positional, the accumulating and the shifting/extreme.
              for f in [ RowNumber; Rank; NTile 2; CumulSum; RollingMean; Lag; CumulMax; CumulMin ] do
                  refused (sprintf "the evaluator (%A)" f) (window { spec with Fn = f })

              // A column the window does not read is refused as one it reads is.
              refusedAs "bonus" "an unread column" (window { spec with As = "bonus" })

              // Before any row is read: a source with no rows refuses as one with rows does.
              let empty =
                  { people with
                      Columns = people.Columns |> List.map (fun c -> column c.Name c.Type []) }

              refused "over no rows" (DataFrame.evalPipeline [ Window spec ] empty |> Result.map ignore)

              // The public row form refuses the same way.
              let rows =
                  [ for i in 0 .. Table.rowCount people - 1 ->
                        people.Columns |> List.map (fun c -> List.item i (Column.toCells c)) ]

              refused "the row form" (DataFrame.windowStep people.Schema rows spec |> Result.map ignore)

              // The incremental seam primes through the same check, both entry points, a resumable
              // prefix fold and a wholesale recompute alike.
              for f in [ RowNumber; CumulSum; Lag ] do
                  let s = { spec with Fn = f }

                  refused
                      (sprintf "the incremental prime (%A)" f)
                      (Incremental.prime DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") [ Window s ] people
                       |> Result.map ignore)

                  refused
                      (sprintf "the prepared incremental prime (%A)" f)
                      (Incremental.primePrepared
                          DataFrame.noResolve
                          Map.empty
                          (RowIdentity.byColumn "name")
                          [ Window s ]
                          (DataFrame.prepare people)
                       |> Result.map ignore)

              // The keys are checked first: an unknown key is named ahead of the output name.
              match window { spec with OrderBy = [ "salry", Asc ] } with
              | Error(UnknownColumn("salry", _)) -> ()
              | other -> failtestf "an unknown order key must be named first, got %A" other

              // A name the input does not carry is the window's own column, as before.
              Expect.equal
                  ((run [ Window { spec with As = "rn" } ] |> okTable).Schema
                   |> List.map (fun (f: Field) -> f.Name))
                  [ "dept"; "name"; "salary"; "bonus"; "rn" ]
                  "a fresh name is appended"

              // A name a previous step produced collides as a source column does.
              refusedAs
                  "d"
                  "a derived column"
                  (run [ Derive("d", col "salary"); Window { spec with As = "d" } ]
                   |> Result.map ignore)

              // The planner agrees: a window is never total, and the planned pipeline refuses as the
              // pipeline as written does, so no pruning ahead of the window removes the collision.
              Expect.isFalse (Plan.isTotal people.Schema (Window spec)) "a colliding window is not total"

              let pruneShape = [ Window spec; Project [ "dept", "dept" ] ]

              refused "the pipeline as written" (run pruneShape |> Result.map ignore)

              refused "the planned pipeline" (run (Plan.rewrite people.Schema pruneShape) |> Result.map ignore)

              // A refresh whose source GAINED the window's output name refuses as the full
              // evaluation of the new source does, rather than resuming the run it primed.
              let gained =
                  { Schema = people.Schema @ [ Field.create "rn" IntType ]
                    Columns =
                      people.Columns
                      @ [ column "rn" IntType (List.init (Table.rowCount people) (fun i -> Int i)) ] }

              let fresh = [ Window { spec with As = "rn" } ]
              let idw = RowIdentity.byColumn "name"

              let full = DataFrame.evalPipeline fresh gained |> Result.map ignore
              refusedAs "rn" "the full evaluation of the grown source" full

              match Incremental.prime DataFrame.noResolve Map.empty idw fresh people with
              | Error e -> failtestf "the prime over the original source refused: %A" e
              | Ok state ->
                  match Delta.diff idw people gained with
                  | Error e -> failtestf "the diff refused: %A" e
                  | Ok delta ->
                      refusedAs
                          "rn"
                          "the refresh over the grown source"
                          (Incremental.refresh DataFrame.noResolve Map.empty idw fresh state delta gained
                           |> Result.map ignore)

          // Phase 468 (D35) — a `Project`, a `GroupBy`, an `Unpivot` and a `Pivot` could each answer a
          // table naming one column twice (Phase 434's finding), which re-enters by name as the first
          // of the two. Each refuses now, naming the verb, the name and both producers.
          testCase
              "A Project, a GroupBy, an Unpivot and a Pivot naming an output twice are refused, naming both producers"
          <| fun _ ->
              let refusedAs (expected: string) (what: string) (r: Result<Table, EvalError>) =
                  match r with
                  | Error(TypeError detail) ->
                      Expect.equal detail (expected + "; give each output a name of its own") what
                  | other -> failtestf "%s: a repeated output name must refuse, got %A" what other

              let names (r: Result<Table, EvalError>) =
                  (okTable r).Schema |> List.map (fun (f: Field) -> f.Name)

              // Project: two pairs naming one output, whatever their sources.
              let project = Project [ "name", "x"; "dept", "x" ]

              refusedAs
                  "project output 'x' is named twice, by the projection of 'name' and by the projection of 'dept'"
                  "a project"
                  (run [ project ])

              refusedAs
                  "project output 'name' is named twice, by the projection of 'name' and by the projection of 'name'"
                  "a project repeating a pair"
                  (run [ Project [ "name", "name"; "name", "name" ] ])

              // GroupBy: a key named as an aggregate, two aggregates of one name, a key twice.
              let groupBy =
                  GroupBy(
                      [ "dept" ],
                      [ { Name = "dept"
                          Fn = Sum
                          Of = "salary"
                          Weight = None } ]
                  )

              refusedAs
                  "groupBy output 'dept' is named twice, by the key 'dept' and by the aggregate over 'salary'"
                  "a key named as an aggregate"
                  (run [ groupBy ])

              refusedAs
                  "groupBy output 's' is named twice, by the aggregate over 'salary' and by the aggregate over 'bonus'"
                  "two aggregates of one name"
                  (run
                      [ GroupBy(
                            [ "dept" ],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "salary"
                                Weight = None }
                              { Name = "s"
                                Fn = Max
                                Of = "bonus"
                                Weight = None } ]
                        ) ])

              refusedAs
                  "groupBy output 'dept' is named twice, by the key 'dept' and by the key 'dept'"
                  "a key twice"
                  (run [ GroupBy([ "dept"; "dept" ], []) ])

              // Unpivot: an id column named as one of the unpivot's own two.
              let unpivot = [ Derive("value", col "salary"); Unpivot([ "value" ], [ "salary" ]) ]

              refusedAs
                  "unpivot output 'value' is named twice, by the id column 'value' and by the unpivot's value column"
                  "an id column named value"
                  (run unpivot)

              refusedAs
                  "unpivot output 'name' is named twice, by the id column 'name' and by the id column 'name'"
                  "an id column twice"
                  (run [ Unpivot([ "name"; "name" ], [ "salary" ]) ])

              // Pivot: an index column named as an `on` value's text — a collision the DATA makes.
              let pivot =
                  [ Derive("eng", col "name")
                    Pivot
                        { Index = [ "eng" ]
                          On = "dept"
                          Values = "salary"
                          Agg = Sum } ]

              refusedAs
                  "pivot output 'eng' is named twice, by the index column 'eng' and by the column for the on value 'eng'"
                  "an index column named as an on value"
                  (run pivot)

              // ...so the same pipeline answers over rows that hold no such value, and an empty frame
              // names only its index.
              Expect.equal
                  (names (run (Filter(col "dept" .= litStr "sales") :: pivot)))
                  [ "eng"; "sales" ]
                  "no `eng` row, no collision"

              // Every unknown name is still named first.
              match
                  run [ Project [ "zz", "x"; "name", "x" ] ],
                  run
                      [ GroupBy(
                            [ "dept" ],
                            [ { Name = "dept"
                                Fn = Sum
                                Of = "zz"
                                Weight = None } ]
                        ) ]
              with
              | Error(UnknownColumn("zz", _)), Error(UnknownColumn("zz", _)) -> ()
              | other -> failtestf "an unknown source must be named ahead of the repeated output, got %A" other

              // Before any row is read: a source with no rows refuses as one with rows does.
              let empty =
                  { people with
                      Columns = people.Columns |> List.map (fun c -> column c.Name c.Type []) }

              for what, p in [ "project", [ project ]; "groupBy", [ groupBy ]; "unpivot", unpivot ] do
                  match DataFrame.evalPipeline p empty with
                  | Error(TypeError detail) -> Expect.stringContains detail "is named twice" (what + " over no rows")
                  | other -> failtestf "%s over no rows must refuse, got %A" what other

              // A distinct name answers, as before.
              Expect.equal (names (run [ Project [ "name", "x"; "dept", "y" ] ])) [ "x"; "y" ] "distinct project"

              Expect.equal
                  (names (
                      run
                          [ GroupBy(
                                [ "dept" ],
                                [ { Name = "total"
                                    Fn = Sum
                                    Of = "salary"
                                    Weight = None } ]
                            ) ]
                  ))
                  [ "dept"; "total" ]
                  "distinct group-by"

              // The incremental seam primes through the same checks — its own project and group-by walk
              // included — and a pivot primes through the reference.
              for what, p in
                  [ "project", [ project ]
                    "groupBy", [ groupBy ]
                    "unpivot", unpivot
                    "pivot", pivot ] do
                  match Incremental.prime DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") p people with
                  | Error(TypeError detail) -> Expect.stringContains detail "is named twice" (what + ": the prime")
                  | Error e -> failtestf "%s: the prime refused with %A" what e
                  | Ok _ -> failtestf "%s: the prime answered a repeated name" what

              // The planner agrees: a repeating projection is not total, and the planned pipeline
              // refuses as the pipeline as written does.
              Expect.isFalse (Plan.isTotal people.Schema project) "a repeating project is not total"

              Expect.isTrue
                  (Plan.isTotal people.Schema (Project [ "name", "x"; "dept", "y" ]))
                  "a distinct project is total"

              refusedAs
                  "project output 'x' is named twice, by the projection of 'name' and by the projection of 'dept'"
                  "the planned pipeline"
                  (run (Plan.rewrite people.Schema [ Sort [ Slot.Lit "name", Asc ]; project ]))

          testCase "Distinct dedupes whole rows, first occurrence wins"
          <| fun _ ->
              let t = run [ Project [ "dept", "dept" ]; Distinct ] |> okTable

              Expect.equal (cellsOf "dept" t) [ Str "eng"; Str "sales" ] "distinct depts in order"

          testCase "Limit with offset"
          <| fun _ ->
              let t = run [ Transform.limit 2 1 ] |> okTable
              Expect.equal (cellsOf "name" t) [ Str "bob"; Str "cy" ] "skip 1, take 2"

          testCase "Window RowNumber partitions + orders"
          <| fun _ ->
              let spec =
                  { PartitionBy = [ "dept" ]
                    OrderBy = [ "name", Asc ]
                    Fn = RowNumber
                    Of = "name"
                    As = "rn" }

              let t = run [ Window spec ] |> okTable
              // rows stay in input order; rn numbers within dept by name order
              // eng: ana(1) bob(2) el(3); sales: cy(1) dee(2)
              Expect.equal
                  (cellsOf "rn" t)
                  [ Int 1; Int 2; Int 1; Int 2; Int 3 ]
                  "per-partition row numbers, input order restored"

          testCase "Window CumulSum is a running float total per partition"
          <| fun _ ->
              let spec =
                  { PartitionBy = [ "dept" ]
                    OrderBy = [ "name", Asc ]
                    Fn = CumulSum
                    Of = "salary"
                    As = "cs" }

              let t = run [ Window spec ] |> okTable
              // eng by name: ana100, bob120, el(null→0): 100,220,220 ; sales: cy90, dee90: 90,180
              Expect.equal
                  (cellsOf "cs" t)
                  [ Float 100.0; Float 220.0; Float 90.0; Float 180.0; Float 220.0 ]
                  "cumulative sum per partition"

          testCase "Join inner on a key"
          <| fun _ ->
              let deptInfo =
                  tbl
                      [ Field.create "dept" StringType; Field.create "region" StringType ]
                      [ column "dept" StringType [ Str "eng"; Str "sales" ]
                        column "region" StringType [ Str "north"; Str "south" ] ]

              let t = run [ Join(Embedded deptInfo, [ "dept", "dept" ], Inner) ] |> okTable

              Expect.equal
                  (cellsOf "region" t)
                  [ Str "north"; Str "north"; Str "south"; Str "south"; Str "north" ]
                  "region joined per dept"

              Expect.stringContains
                  (String.concat "," (Table.columnNames t))
                  "dept_right"
                  "colliding right key is suffixed"

          // Phase 411 — a left that already carries `x` and `x_right`, joined to a right carrying `x`:
          // the right `x` must not ALSO be named `x_right`, or the table re-entering the evaluator
          // reads the left's column under the right's name.
          testCase "A join never names two columns alike, so a re-entered table reads the right column"
          <| fun _ ->
              let left =
                  tbl
                      [ Field.create "k" IntType
                        Field.create "x" IntType
                        Field.create "x_right" IntType ]
                      [ column "k" IntType [ Int 1; Int 2 ]
                        column "x" IntType [ Int 10; Int 20 ]
                        column "x_right" IntType [ Int 100; Int 200 ] ]

              let right =
                  tbl
                      [ Field.create "kk" IntType; Field.create "x" IntType ]
                      [ column "kk" IntType [ Int 1; Int 2 ]; column "x" IntType [ Int 7; Int 8 ] ]

              let joined =
                  DataFrame.evalPipeline [ Join(Embedded right, [ "k", "kk" ], Inner) ] left
                  |> okTable

              let names = Table.columnNames joined

              Expect.equal names [ "k"; "x"; "x_right"; "kk"; "x_right_2" ] "the second collision takes the next suffix"
              Expect.equal (List.distinct names) names "no name is repeated"

              // The table re-enters (`evalPipeline` opens it with `Frame.ofTable`) and reads the right's
              // `x` by the name the join gave it.
              let rightX = List.item 4 names

              let reread = DataFrame.evalPipeline [ Project [ rightX, "rx" ] ] joined |> okTable

              Expect.equal (cellsOf "rx" reread) [ Int 7; Int 8 ] "the right's x, not the left's x_right"

              // The static schema says exactly what the evaluator emitted.
              let k =
                  SchemaWalk.ofPipeline left.Schema [ Join(Embedded right, [ "k", "kk" ], Inner) ]

              Expect.isTrue (SchemaWalk.isClosed k) "a closed input over an embedded right stays closed"
              Expect.equal (SchemaWalk.names k) names "static and evaluated agree"

          testCase "A join's right names are unique against the right's own names too"
          <| fun _ ->
              // The right carries `x` (colliding with the left) AND its own `x_right`: the renamed `x`
              // must step past the right's `x_right` as well as the left's names.
              let left =
                  tbl
                      [ Field.create "k" IntType; Field.create "x" IntType ]
                      [ column "k" IntType [ Int 1 ]; column "x" IntType [ Int 10 ] ]

              let right =
                  tbl
                      [ Field.create "k" IntType
                        Field.create "x" IntType
                        Field.create "x_right" IntType ]
                      [ column "k" IntType [ Int 1 ]
                        column "x" IntType [ Int 7 ]
                        column "x_right" IntType [ Int 70 ] ]

              let joined =
                  DataFrame.evalPipeline [ Join(Embedded right, [ "k", "k" ], Left) ] left
                  |> okTable

              Expect.equal
                  (Table.columnNames joined)
                  [ "k"; "x"; "k_right"; "x_right_2"; "x_right" ]
                  "a non-colliding right name keeps its own name; a colliding one steps past it"

              Expect.equal (cellsOf "x_right_2" joined) [ Int 7 ] "the renamed right x"
              Expect.equal (cellsOf "x_right" joined) [ Int 70 ] "the right's own x_right"

          testCase "Union concatenates matching-schema rows"
          <| fun _ ->
              let t =
                  run [ Transform.limit 1 0; Union(Embedded(run [ Transform.limit 1 4 ] |> okTable)) ]
                  |> okTable

              Expect.equal (cellsOf "name" t) [ Str "ana"; Str "el" ] "first row ∪ last row"

          testCase "Pivot spreads on-values into columns"
          <| fun _ ->
              let t =
                  run
                      [ Pivot
                            { Index = [ "dept" ]
                              On = "name"
                              Values = "salary"
                              Agg = Max } ]
                  |> okTable
              // columns = dept + each distinct name (sorted): ana,bob,cy,dee,el
              Expect.equal (Table.columnNames t) [ "dept"; "ana"; "bob"; "cy"; "dee"; "el" ] "one column per name"
              Expect.equal (cellsOf "ana" t) [ Int 100; Null ] "eng.ana=100, sales.ana=null"

          testCase "Unpivot melts value columns into (variable, value)"
          <| fun _ ->
              let small =
                  tbl
                      [ Field.create "id" IntType
                        Field.create "x" IntType
                        Field.create "y" IntType ]
                      [ column "id" IntType [ Int 1 ]
                        column "x" IntType [ Int 7 ]
                        column "y" IntType [ Int 8 ] ]

              let t = DataFrame.evalPipeline [ Unpivot([ "id" ], [ "x"; "y" ]) ] small |> okTable
              Expect.equal (Table.columnNames t) [ "id"; "variable"; "value" ] "melt shape"
              Expect.equal (cellsOf "variable" t) [ Str "x"; Str "y" ] "one row per value var"
              Expect.equal (cellsOf "value" t) [ Int 7; Int 8 ] "values melted"

          testCase "scalar functions: round half away from zero, upper, length, datePart"
          <| fun _ ->
              let s =
                  tbl
                      [ Field.create "f" FloatType
                        Field.create "name" StringType
                        Field.create "d" DateType ]
                      [ column "f" FloatType [ Float 2.5; Float -2.5 ]
                        column "name" StringType [ Str "ab"; Str "cde" ]
                        column "d" DateType [ Date "2026-06-22"; Date "1999-12-31" ] ]

              let t =
                  DataFrame.evalPipeline
                      [ Derive("r", ApplyFn(Round, [ col "f" ]))
                        Derive("u", ApplyFn(Upper, [ col "name" ]))
                        Derive("len", ApplyFn(Length, [ col "name" ]))
                        Derive("yr", ApplyFn(DatePart, [ litStr "year"; col "d" ])) ]
                      s
                  |> okTable

              Expect.equal (cellsOf "r" t) [ Float 3.0; Float -3.0 ] "half away from zero (not banker's)"
              Expect.equal (cellsOf "u" t) [ Str "AB"; Str "CDE" ] "upper"
              Expect.equal (cellsOf "len" t) [ Int 2; Int 3 ] "length"
              Expect.equal (cellsOf "yr" t) [ Int 2026; Int 1999 ] "datePart year"

          testCase "float canonicalisation: derived floats encode via the Wire layout"
          <| fun _ ->
              let t = run [ Derive("d", col "salary" ./ litInt 3) ] |> okTable
              let json = ColumnCodec.encode (Embedded t)
              Expect.stringContains json (Json.render (JFloat(100.0 / 3.0))) "100/3 renders canonically"

          testCase "unknown column is a named EvalError, not a throw"
          <| fun _ ->
              match DataFrame.evalPipeline [ Filter(col "nope") ] people with
              | Error(UnknownColumn("nope", _)) -> ()
              | other -> failtestf "expected UnknownColumn, got %A" other

          // ---- wire codec ----

          testCase "every verb round-trips through the canonical pipeline codec"
          <| fun _ ->
              let pipeline =
                  [ Filter(and' (col "salary" .> litInt 50) (not' (col "dept" .= litStr "x")))
                    Project [ "dept", "dept"; "salary", "salary" ]
                    Derive("c", coalesce [ col "salary"; litNull ])
                    GroupBy(
                        [ "dept" ],
                        [ { Name = "s"
                            Fn = Sum
                            Of = "salary"
                            Weight = None } ]
                    )
                    Join(Embedded people, [ "dept", "dept" ], Left)
                    Window
                        { PartitionBy = [ "dept" ]
                          OrderBy = [ "s", Desc ]
                          Fn = Rank
                          Of = "s"
                          As = "rk" }
                    Pivot
                        { Index = [ "dept" ]
                          On = "s"
                          Values = "s"
                          Agg = Mean }
                    Unpivot([ "dept" ], [ "s" ])
                    Transform.sortBy [ "dept", Asc ]
                    Distinct
                    Transform.limit 10 0
                    Union(Embedded people)
                    Derive("cast", cast FloatType (ApplyFn(Substr, [ litStr "hello"; litInt 1; litInt 3 ]))) ]

              let once = DataFrameCodec.encodePipeline pipeline

              match DataFrameCodec.decodePipeline once with
              | Error e -> failtestf "decode failed: %s" (ColumnCodec.errorString e)
              | Ok p2 ->
                  Expect.equal p2 pipeline "decode reproduces the pipeline"
                  Expect.equal (DataFrameCodec.encodePipeline p2) once "re-encode is byte-identical"

          // ---- Phase 89 — the flat filter-step coercion ----

          testCase "Phase 89 — flat param filter coerces to the canonical predicate + round-trips"
          <| fun _ ->
              let flat = """[{"$type":"filter","column":"variety","op":"eq","param":"variety"}]"""

              let canonical =
                  DataFrameCodec.encodePipeline [ Filter(col "variety" .= param "variety") ]

              match DataFrameCodec.decodePipeline flat with
              | Error e -> failtestf "decode failed: %s" (ColumnCodec.errorString e)
              | Ok p ->
                  Expect.equal p [ Filter(col "variety" .= param "variety") ] "coerces to the nested predicate"

                  Expect.equal (DataFrameCodec.encodePipeline p) canonical "re-encodes to the canonical bytes"

          testCase "Phase 89 — flat value filter coerces (scalar literal right-hand side)"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"filter","column":"tonnes","op":"gt","value":4}]""" with
              | Ok [ Filter(Binary(Gt, Col "tonnes", Lit(Int 4))) ] -> ()
              | other -> failtestf "expected the coerced literal predicate, got %A" other

          testCase "Phase 89 — a flat op outside the binary roster rejects with the enumeration"
          <| fun _ ->
              // `contains` was the original probe here; it COERCES as of Phase 90 — `like` stays out.
              match
                  DataFrameCodec.decodePipeline """[{"$type":"filter","column":"desk","op":"like","param":"search"}]"""
              with
              | Error(UnknownTag("like", expected)) ->
                  Expect.contains expected "eq" "roster is enumerated"
                  Expect.contains expected "contains" "the Phase-90 string ops joined the roster"
              | other -> failtestf "expected UnknownType like, got %A" other

          testCase "Phase 89 — both param AND value rejects didactically"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline """[{"$type":"filter","column":"x","op":"eq","param":"p","value":1}]"""
              with
              | Error(MalformedShape d) -> Expect.stringContains d "exactly ONE" "names the choice"
              | other -> failtestf "expected MalformedShape, got %A" other

          testCase "Phase 89 — a filter step with neither pred nor the flat triple names both forms"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"filter"}]""" with
              | Error(MalformedShape d) ->
                  Expect.stringContains d "flat short form" "names the flat form"
                  Expect.stringContains d "pred" "names the canonical form"
              | other -> failtestf "expected MalformedShape, got %A" other

          // ---- Phase 90 — expression-algebra completion ----

          testCase "Phase 90 — Contains filters ordinally; the flat form coerces it"
          <| fun _ ->
              let t = run [ Filter(contains (col "name") (litStr "e")) ] |> okTable
              Expect.equal (cellsOf "name" t) [ Str "dee"; Str "el" ] "substring match"

              match
                  DataFrameCodec.decodePipeline """[{"$type":"filter","column":"desk","op":"contains","param":"q"}]"""
              with
              | Ok [ Filter(Binary(Contains, Col "desk", Param "q")) ] -> ()
              | other -> failtestf "expected the coerced contains predicate, got %A" other

          testCase "Phase 90 — the case-insensitive search idiom (Lower both sides)"
          <| fun _ ->
              let pred =
                  contains (ApplyFn(Lower, [ col "name" ])) (ApplyFn(Lower, [ litStr "AN" ]))

              let t = run [ Filter pred ] |> okTable
              Expect.equal (cellsOf "name" t) [ Str "ana" ] "ANA matches an"

          testCase "Phase 90 — StartsWith / EndsWith + null propagation through string predicates"
          <| fun _ ->
              let t = run [ Filter(startsWith (col "name") (litStr "d")) ] |> okTable
              Expect.equal (cellsOf "name" t) [ Str "dee" ] "startsWith"
              let t2 = run [ Filter(endsWith (col "name") (litStr "b")) ] |> okTable
              Expect.equal (cellsOf "name" t2) [ Str "bob" ] "endsWith"
              let t3 = run [ Derive("x", contains litNull (litStr "a")) ] |> okTable
              Expect.equal (cellsOf "x" t3) [ Null; Null; Null; Null; Null ] "null operand propagates"

          testCase "Phase 90 — Concat stringifies non-null args; any null propagates"
          <| fun _ ->
              let e = ApplyFn(Concat, [ col "name"; litStr " #"; col "salary" ])

              let t = run [ Derive("label", e) ] |> okTable

              Expect.equal
                  (cellsOf "label" t)
                  [ Str "ana #100"; Str "bob #120"; Str "cy #90"; Str "dee #90"; Null ]
                  "ints stringify like Cast StringType; el's null salary propagates"

          testCase "Phase 90 — Trim strips exactly the pinned ASCII set"
          <| fun _ ->
              let e = ApplyFn(Trim, [ litStr "\t  padded\r\n " ])
              let t = run [ Derive("x", e) ] |> okTable
              Expect.equal (List.head (cellsOf "x" t)) (Str "padded") "space/tab/CR/LF stripped"
              // U+00A0 (NBSP) is NOT in the pinned set — .NET IsWhiteSpace would strip it; we must not.
              let nb = run [ Derive("x", ApplyFn(Trim, [ litStr "\u00A0x" ])) ] |> okTable
              Expect.equal (List.head (cellsOf "x" nb)) (Str "\u00A0x") "NBSP survives (parity pin)"

          testCase "Phase 90 — Replace is literal replace-all; empty find is the identity"
          <| fun _ ->
              let go find repl subj =
                  let e = ApplyFn(Replace, [ litStr subj; litStr find; litStr repl ])
                  run [ Derive("x", e) ] |> okTable |> cellsOf "x" |> List.head

              Expect.equal (go "a" "o" "banana") (Str "bonono") "replace-all"
              Expect.equal (go "" "o" "banana") (Str "banana") "empty find => unchanged (pinned)"

          testCase "Phase 90 — DateDiffDays is civil-day arithmetic (leap year pinned)"
          <| fun _ ->
              let go a b =
                  let e = ApplyFn(DateDiffDays, [ litStr a; litStr b ])
                  run [ Derive("x", e) ] |> okTable |> cellsOf "x" |> List.head

              Expect.equal (go "2024-02-28" "2024-03-01") (Int 2) "2024 is a leap year"
              Expect.equal (go "2023-02-28" "2023-03-01") (Int 1) "2023 is not"
              Expect.equal (go "2026-07-18" "2026-07-01") (Int(-17)) "negative when `to` is earlier"
              Expect.equal (go "2026-07-18" "2026-07-18T14:30:00") (Int 0) "timestamp slices to its date"

              match run [ Derive("x", ApplyFn(DateDiffDays, [ litStr "yesterday"; litStr "2026-07-18" ])) ] with
              | Error(TypeError d) -> Expect.stringContains d "YYYY-MM-DD" "didactic parse reject"
              | other -> failtestf "expected TypeError, got %A" other

          testCase "Phase 90 — InList is SQL three-valued membership"
          <| fun _ ->
              let e = inList (col "salary") [ litInt 90; litNull ]
              let t = run [ Derive("m", e) ] |> okTable

              Expect.equal
                  (cellsOf "m" t)
                  [ Null; Null; Bool true; Bool true; Null ]
                  "match => true; no match past a null item => null; null subject => null"

              let plain = inList (col "salary") [ litInt 100; litInt 120 ]
              let t2 = run [ Filter plain ] |> okTable
              Expect.equal (cellsOf "name" t2) [ Str "ana"; Str "bob" ] "filter keeps only true"

          testCase "Phase 90 — IsNull is total (never null) and filters the honest way"
          <| fun _ ->
              let t = run [ Derive("miss", isNull' (col "bonus")) ] |> okTable

              Expect.equal
                  (cellsOf "miss" t)
                  [ Bool false; Bool true; Bool false; Bool false; Bool false ]
                  "always Bool"

              let t2 = run [ Filter(isNull' (col "salary")) ] |> okTable
              Expect.equal (cellsOf "name" t2) [ Str "el" ] "the null-salary row"

          testCase "Phase 90 — the new wire forms round-trip byte-stably"
          <| fun _ ->
              let p =
                  [ Filter(contains (ApplyFn(Lower, [ col "name" ])) (ApplyFn(Lower, [ param "q" ])))
                    Filter(inList (col "dept") [ litStr "eng"; litStr "ops" ])
                    Filter(not' (isNull' (col "bonus")))
                    Derive("label", ApplyFn(Concat, [ col "name"; litStr " ("; col "dept"; litStr ")" ]))
                    Derive("days", ApplyFn(DateDiffDays, [ col "name"; litStr "2026-07-18" ])) ]

              let bytes = DataFrameCodec.encodePipeline p

              match DataFrameCodec.decodePipeline bytes with
              | Error e -> failtestf "round-trip decode failed: %s" (ColumnCodec.errorString e)
              | Ok p2 ->
                  Expect.equal p2 p "tree-identical"
                  Expect.equal (DataFrameCodec.encodePipeline p2) bytes "byte-identical"

          testCase "Phase 90 — malformed in/isNull reject didactically; the expr roster names them"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"filter","pred":{"$type":"in","expr":{"$type":"col","name":"x"}}}]"""
              with
              | Error(MissingField "items") -> ()
              | other -> failtestf "expected MissingField items, got %A" other

              match DataFrameCodec.decodePipeline """[{"$type":"filter","pred":{"$type":"frob"}}]""" with
              | Error(UnknownTag("frob", expected)) ->
                  Expect.contains expected "in" "roster gained in"
                  Expect.contains expected "isNull" "roster gained isNull"
              | other -> failtestf "expected UnknownType frob, got %A" other

          // ---- Phase 92 — pipeline-step field aliases (pilot-4 census) ----

          testCase "Phase 92 — sort accepts keys/column/descending aliases and normalises"
          <| fun _ ->
              let flat =
                  """[{"$type":"sort","keys":[{"column":"revenue","descending":true},{"column":"name","descending":false}]}]"""

              match DataFrameCodec.decodePipeline flat with
              | Ok [ Sort [ (Slot.Lit "revenue", Desc); (Slot.Lit "name", Asc) ] as p ] ->
                  let canonical =
                      DataFrameCodec.encodePipeline [ Transform.sortBy [ "revenue", Desc; "name", Asc ] ]

                  Expect.equal (DataFrameCodec.encodePipeline [ p ]) canonical "re-encodes canonically"
              | other -> failtestf "expected the coerced sort, got %A" other

          testCase "Phase 92 — groupBy accepts by/aggregations/{column,op,as} + avg and normalises"
          <| fun _ ->
              let flat =
                  """[{"$type":"groupBy","by":["dept"],"aggregations":[{"column":"salary","op":"avg","as":"avgPay"}]}]"""

              match DataFrameCodec.decodePipeline flat with
              | Ok [ GroupBy([ "dept" ],
                             [ { Name = "avgPay"
                                 Fn = Mean
                                 Of = "salary"
                                 Weight = None } ]) ] -> ()
              | other -> failtestf "expected the coerced groupBy, got %A" other

          testCase "Phase 92 — limit accepts count and defaults offset to 0"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"limit","count":10}]""" with
              | Ok [ Limit(Slot.Lit 10, Slot.Lit 0) ] -> ()
              | other -> failtestf "expected Limit(10,0), got %A" other

          testCase "Phase 92 — both canonical and alias present rejects didactically"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"limit","n":5,"count":10}]""" with
              | Error(MalformedShape d) -> Expect.stringContains d "not both" "names the ambiguity"
              | other -> failtestf "expected MalformedShape, got %A" other

              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"sort","by":[{"col":"x","dir":"asc","descending":true}]}]"""
              with
              | Error(MalformedShape d) -> Expect.stringContains d "descending" "names the alias"
              | other -> failtestf "expected MalformedShape, got %A" other

          // ---- `0.28.0` (D48) — a column-naming member is spelled out: `columns` / `column` ----
          //
          // Three claims per member, each able to go red on its own: the canonical BYTES (a revert
          // of the encoder fails this line), the pre-rename spelling still DECODING to the same
          // tree and normalising to the canonical bytes on re-encode, and both spellings together
          // being REFUSED by the existing ambiguity error rather than silently preferring one.

          testCase "0.28.0 — project emits `columns`; `cols` decodes to the same tree and normalises"
          <| fun _ ->
              let pipeline = [ Project [ "name", "who"; "salary", "pay" ] ]
              let canonical = DataFrameCodec.encodePipeline pipeline

              Expect.equal
                  canonical
                  "[{\"$type\":\"project\",\"columns\":[{\"a\":\"name\",\"b\":\"who\"},{\"a\":\"salary\",\"b\":\"pay\"}]}]"
                  "the canonical member is `columns`"

              let legacy =
                  """[{"$type":"project","cols":[{"a":"name","b":"who"},{"a":"salary","b":"pay"}]}]"""

              match DataFrameCodec.decodePipeline legacy, DataFrameCodec.decodePipeline canonical with
              | Ok viaAlias, Ok viaCanonical ->
                  Expect.equal viaAlias pipeline "the `cols` alias decodes to the same tree"
                  Expect.equal viaCanonical pipeline "and so does `columns`"

                  Expect.equal
                      (DataFrameCodec.encodePipeline viaAlias)
                      canonical
                      "an aliased document re-encodes as `columns`"
              | other -> failtestf "expected both spellings to decode, got %A" other

          testCase "0.28.0 — project carrying BOTH `columns` and `cols` is refused as ambiguous"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"project","columns":[{"a":"x","b":"x"}],"cols":[{"a":"y","b":"y"}]}]"""
              with
              | Error(MalformedShape d) ->
                  Expect.stringContains d "\"columns\" (canonical)" "names `columns` as the canonical spelling"
                  Expect.stringContains d "\"cols\" (alias)" "names `cols` as the alias"
                  Expect.stringContains d "not both" "names the ambiguity"
              | other -> failtestf "expected the ambiguity refusal, got %A" other

          testCase "0.28.0 — a sort key emits `column`; `col` decodes to the same tree and normalises"
          <| fun _ ->
              let pipeline = [ Transform.sortBy [ "total", Desc ] ]
              let canonical = DataFrameCodec.encodePipeline pipeline

              Expect.equal
                  canonical
                  "[{\"$type\":\"sort\",\"by\":[{\"column\":\"total\",\"dir\":\"desc\"}]}]"
                  "the canonical member is `column`"

              match DataFrameCodec.decodePipeline """[{"$type":"sort","by":[{"col":"total","dir":"desc"}]}]""" with
              | Ok viaAlias ->
                  Expect.equal viaAlias pipeline "the pre-rename `col` spelling decodes to the same tree"
                  Expect.equal (DataFrameCodec.encodePipeline viaAlias) canonical "and re-encodes as `column`"
              | other -> failtestf "expected the `col` spelling to decode, got %A" other

          testCase "0.28.0 — a sort key carrying BOTH `column` and `col` is refused as ambiguous"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline """[{"$type":"sort","by":[{"column":"a","col":"b","dir":"asc"}]}]"""
              with
              | Error(MalformedShape d) ->
                  Expect.stringContains d "\"column\" (canonical)" "names `column` as the canonical spelling"
                  Expect.stringContains d "\"col\" (alias)" "names `col` as the alias"
                  Expect.stringContains d "not both" "names the ambiguity"
              | other -> failtestf "expected the ambiguity refusal, got %A" other

          testCase "0.28.0 — a window's frame ordering emits `column`, and `col` still decodes"
          <| fun _ ->
              let pipeline =
                  [ Window
                        { PartitionBy = [ "dept" ]
                          OrderBy = [ "name", Asc ]
                          Fn = Rank
                          Of = "salary"
                          As = "rk" } ]

              let canonical = DataFrameCodec.encodePipeline pipeline

              Expect.stringContains
                  canonical
                  "\"orderBy\":[{\"column\":\"name\",\"dir\":\"asc\"}]"
                  "the frame ordering names `column`"

              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"window","partitionBy":["dept"],"orderBy":[{"col":"name","dir":"asc"}],"fn":"rank","of":"salary","as":"rk"}]"""
              with
              | Ok viaAlias ->
                  Expect.equal viaAlias pipeline "the pre-rename `col` spelling decodes to the same tree"
                  Expect.equal (DataFrameCodec.encodePipeline viaAlias) canonical "and re-encodes as `column`"
              | other -> failtestf "expected the `col` spelling to decode, got %A" other

          // ---- CumulSum rename (wire tag; legacy alias admitted) ----

          testCase "CumulSum — canonical tag is cumulSum; legacy cumSum coerces and normalises"
          <| fun _ ->
              let mk (tag: string) =
                  let template =
                      """[{"$type":"window","partitionBy":["dept"],"orderBy":[{"col":"name","dir":"asc"}],"fn":"FNTAG","of":"salary","as":"running"}]"""

                  template.Replace("FNTAG", tag)

              let canonical = mk "cumulSum"
              let legacy = mk "cumSum"

              match DataFrameCodec.decodePipeline canonical, DataFrameCodec.decodePipeline legacy with
              | Ok p1, Ok p2 ->
                  Expect.equal p1 p2 "legacy alias decodes to the same tree"

                  Expect.stringContains
                      (DataFrameCodec.encodePipeline p2)
                      "cumulSum"
                      "re-encode emits the canonical tag"
              | a, b -> failtestf "decode failed: %A" (a, b)

          // ---- Phase 91 — list-valued params (InParam) ----

          testCase "Phase 91 — in with param decodes to InParam; both items+param rejects"
          <| fun _ ->
              let src =
                  """[{"$type":"filter","pred":{"$type":"in","expr":{"$type":"col","name":"dept"},"param":"depts"}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok([ Filter(InParam(Col "dept", "depts")) ] as p) ->
                  match DataFrameCodec.decodePipeline (DataFrameCodec.encodePipeline p) with
                  | Ok p2 -> Expect.equal p2 p "round-trips"
                  | Error e -> failtestf "round-trip failed: %s" (ColumnCodec.errorString e)
              | other -> failtestf "expected InParam, got %A" other

              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"filter","pred":{"$type":"in","expr":{"$type":"col","name":"d"},"items":[],"param":"p"}}]"""
              with
              | Error(MalformedShape d) -> Expect.stringContains d "exactly ONE" "names the choice"
              | other -> failtestf "expected MalformedShape, got %A" other

          testCase "Phase 91 — substituteListParams binds the selection; unbound InParam is strict"
          <| fun _ ->
              let pipeline = [ Filter(inParam (col "dept") "depts") ]
              Expect.equal (Transform.paramsOf pipeline) [ "depts" ] "list params surface in paramsOf"

              let bound =
                  Transform.substituteListParams (Map.ofList [ "depts", [ Str "eng" ] ]) pipeline

              Expect.equal
                  (run bound |> okTable |> cellsOf "name")
                  [ Str "ana"; Str "bob"; Str "el" ]
                  "filters by the bound selection"

              match run pipeline with
              | Error(UnboundParam("depts", _)) -> ()
              | other -> failtestf "expected UnboundParam, got %A" other

          // ---- Phase 93 — the stretch-wave-2 alias wave ----

          testCase "Phase 93 — predicate aliases pred; expr-level contains + call/apply coerce"
          <| fun _ ->
              // The exact tier-a-055 shakedown shape: predicate + expr-level contains over
              // call/lower on both sides -> the canonical nested Binary(Contains, ...).
              let src =
                  """[{"$type":"filter","predicate":{"$type":"contains","expr":{"$type":"call","fn":"lower","args":[{"$type":"col","name":"name"}]},"other":{"$type":"call","fn":"lower","args":[{"$type":"param","name":"search"}]}}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok([ Filter(Binary(Contains, ApplyFn(Lower, [ Col "name" ]), ApplyFn(Lower, [ Param "search" ]))) ] as p) ->
                  let canonical = DataFrameCodec.encodePipeline p

                  match DataFrameCodec.decodePipeline canonical with
                  | Ok p2 -> Expect.equal p2 p "normalises + round-trips"
                  | Error e -> failtestf "round-trip failed: %s" (ColumnCodec.errorString e)
              | other -> failtestf "expected the coerced contains predicate, got %A" other

          testCase "Phase 93 — the tier-a-057 shape: predicate + in/param coerces to InParam"
          <| fun _ ->
              let src =
                  """[{"$type":"filter","predicate":{"$type":"in","expr":{"$type":"col","name":"category"},"param":"cats"}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok [ Filter(InParam(Col "category", "cats")) ] -> ()
              | other -> failtestf "expected InParam, got %A" other

          testCase "Phase 93 — sort-entry direction spelling + directionless default asc"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"sort","by":[{"column":"revenue","direction":"desc"},{"column":"name"}]}]"""
              with
              | Ok [ Sort [ (Slot.Lit "revenue", Desc); (Slot.Lit "name", Asc) ] ] -> ()
              | other -> failtestf "expected the coerced sort, got %A" other

          testCase "Phase 93 — both pred and predicate rejects; left+expr rejects"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"filter","pred":{"$type":"col","name":"x"},"predicate":{"$type":"col","name":"x"}}]"""
              with
              | Error(MalformedShape d) -> Expect.stringContains d "not both" "names the ambiguity"
              | other -> failtestf "expected MalformedShape, got %A" other

          // ---- Phase 94 — the pilot-5 lenient wave (flat logical/comparison spellings) ----

          testCase "Phase 94 — the pilot-5 shape: variadic or/exprs folds to nested Binary(Or)"
          <| fun _ ->
              // The exact gemini n=1 emission shape (tier-a-025/050/051): a flat OR node
              // with an exprs array over binary comparisons.
              let src =
                  """[{"$type":"filter","pred":{"$type":"or","exprs":[{"$type":"binary","op":"eq","left":{"$type":"col","name":"a"},"right":{"$type":"lit","cell":{"$type":"Int","value":1}}},{"$type":"binary","op":"eq","left":{"$type":"col","name":"a"},"right":{"$type":"lit","cell":{"$type":"Int","value":2}}},{"$type":"binary","op":"eq","left":{"$type":"col","name":"a"},"right":{"$type":"lit","cell":{"$type":"Int","value":3}}}]}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok([ Filter(Binary(Or, Binary(Or, Binary(Eq, _, _), Binary(Eq, _, _)), Binary(Eq, _, _))) ] as p) ->
                  let canonical = DataFrameCodec.encodePipeline p

                  match DataFrameCodec.decodePipeline canonical with
                  | Ok p2 -> Expect.equal p2 p "normalises + round-trips"
                  | Error e -> failtestf "round-trip failed: %s" (ColumnCodec.errorString e)
              | other -> failtestf "expected the left-folded Or tree, got %A" other

          testCase "Phase 94 — flat and with left/right; flat eq with expr/other aliases"
          <| fun _ ->
              let src =
                  """[{"$type":"filter","pred":{"$type":"and","left":{"$type":"eq","expr":{"$type":"col","name":"x"},"other":{"$type":"param","name":"p"}},"right":{"$type":"gt","left":{"$type":"col","name":"y"},"right":{"$type":"lit","cell":{"$type":"Int","value":0}}}}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok [ Filter(Binary(And, Binary(Eq, Col "x", Param "p"), Binary(Gt, Col "y", Lit(Int 0)))) ] -> ()
              | other -> failtestf "expected the coerced And/Eq/Gt tree, got %A" other

          testCase "Phase 94 — a single-element or/exprs collapses to the inner expr; empty rejects"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"filter","pred":{"$type":"or","exprs":[{"$type":"col","name":"flag"}]}}]"""
              with
              | Ok [ Filter(Col "flag") ] -> ()
              | other -> failtestf "expected the collapsed single expr, got %A" other

              match DataFrameCodec.decodePipeline """[{"$type":"filter","pred":{"$type":"or","exprs":[]}}]""" with
              | Error(MalformedShape d) -> Expect.stringContains d "non-empty" "names the constraint"
              | other -> failtestf "expected MalformedShape, got %A" other

          testCase "Phase 94 — flat scalar-fn spellings: fn-alias node + bare fn-name node (args/expr)"
          <| fun _ ->
              // The observed shapes: {"$type":"fn","fn":"lower","args":[…]} (opus@low,
              // tier-a-051) and {"$type":"lower","expr":…} (gemini, tier-a-055).
              let src =
                  """[{"$type":"filter","pred":{"$type":"binary","left":{"$type":"fn","fn":"lower","args":[{"$type":"col","name":"desk"}]},"op":"contains","right":{"$type":"lower","expr":{"$type":"param","name":"q"}}}}]"""

              match DataFrameCodec.decodePipeline src with
              | Ok([ Filter(Binary(Contains, ApplyFn(Lower, [ Col "desk" ]), ApplyFn(Lower, [ Param "q" ]))) ] as p) ->
                  let canonical = DataFrameCodec.encodePipeline p

                  match DataFrameCodec.decodePipeline canonical with
                  | Ok p2 -> Expect.equal p2 p "normalises + round-trips"
                  | Error e -> failtestf "round-trip failed: %s" (ColumnCodec.errorString e)
              | other -> failtestf "expected the coerced ApplyFn pair, got %A" other

          testCase "pipeline decode rejects an unknown step kind with the enumeration"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"frobnicate"}]""" with
              | Error(UnknownTag("frobnicate", _)) -> ()
              | other -> failtestf "expected UnknownType, got %A" other

          // ---- transformLaws (cross-host parity contract) ----

          testCase "transformLaws certifies the reference against itself (and has teeth)"
          <| fun _ ->
              // a generator of (table, pipeline) samples over a fixed schema. Phase 223 — `strata`
              // says how many pipeline shapes are drawn from: the first five are well-formed, and the
              // sixth filters on a column the table does not carry, so the reference REFUSES it in
              // every table. `gen` draws all six, so the Error/Error parity arm the family now guards
              // is a stratum of the generator; `safeGen` is the old five-shape draw, kept as the
              // refusal-free generator the must-fail case below runs.
              let genOver (strata: int) (rng: ConfRng.T) =
                  let pick n r = ConfRng.intBelow n r
                  let n, r1 = pick 4 rng
                  let rows = n + 1

                  let mkInt i =
                      if (i * 7) % 5 = 0 then Null else Int(i * 3 - 4)

                  let table =
                      tbl
                          [ Field.create "g" StringType; Field.create "v" IntType ]
                          [ column "g" StringType [ for i in 0 .. rows - 1 -> Str(if i % 2 = 0 then "a" else "b") ]
                            column "v" IntType [ for i in 0 .. rows - 1 -> mkInt i ] ]

                  let stepKind, r2 = pick strata r1

                  let pipeline =
                      match stepKind with
                      | 0 -> [ Filter(col "v" .> litInt 0) ]
                      | 1 -> [ Transform.sortBy [ "v", Asc ]; Distinct ]
                      | 2 -> [ Derive("w", col "v" .+ litInt 1) ]
                      | 3 ->
                          [ GroupBy(
                                [ "g" ],
                                [ { Name = "s"
                                    Fn = Sum
                                    Of = "v"
                                    Weight = None } ]
                            ) ]
                      | 4 -> [ Transform.limit 2 0 ]
                      | _ -> [ Filter(col "nope" .> litInt 0) ]

                  (table, pipeline), r2

              let gen = genOver 6
              let safeGen = genOver 5

              match Conformance.transformLaws DataFrame.evalPipeline gen 7 200 with
              | results when results |> List.forall (fun r -> r.Passed) -> ()
              | results ->
                  let bad = results |> List.filter (fun r -> not r.Passed)
                  failtestf "reference self-parity failed: %A" bad

              // teeth: a deliberately-wrong evaluator (drops all rows) must fail parity
              let broken _ (input: Table) =
                  Ok
                      { input with
                          Columns = input.Columns |> List.map (fun c -> KitColumn.create c.Name c.Type []) }

              let teeth = Conformance.transformLaws broken gen 7 50
              Expect.isFalse (teeth |> List.forall (fun r -> r.Passed)) "a wrong evaluator is caught"

              // Phase 223 — the must-fail case: over only well-formed pipelines every subject law
              // passes, and the refused-pipeline guard is the one line that says the Error/Error arm
              // was never compared.
              Expect.equal
                  (Conformance.transformLaws DataFrame.evalPipeline safeGen 7 200
                   |> List.filter (fun r -> not r.Passed)
                   |> List.map (fun r -> r.Law))
                  [ SampleAdequacy.lawPrefix "Conformance.transformLaws"
                    + "the sample reached every refused pipeline the laws distinguish" ]
                  "a refusal-free generator turns transformLaws red on exactly the refused-pipeline guard"

          // ---- the shared canonical `$type` discipline (Stage 1 unification) ----

          testCase "transform + ColExpr + Cell wire carries $type, keys Ordinal-sorted"
          <| fun _ ->
              let json = DataFrameCodec.encodePipeline [ Filter(col "x" .> litInt 5) ]

              Expect.stringStarts json "[{\"$type\":\"filter\"" "$type is the canonical first key of a step"
              Expect.stringContains json "\"$type\":\"binary\"" "nested ColExpr carries $type"
              Expect.stringContains json "\"$type\":\"col\"" "Col carries $type"
              Expect.stringContains json "\"$type\":\"Int\"" "Cell literal carries $type"
              // no legacy `kind` discriminator survives the realignment
              Expect.isFalse (json.Contains "\"kind\":\"filter\"") "the legacy kind tag is gone"

          // ---- Phase 39: pinned integer-overflow & cast safety ----

          testCase "int Mul that overflows int32 is a named OverflowError, not a wrap"
          <| fun _ ->
              let big =
                  tbl [ Field.create "a" IntType ] [ column "a" IntType [ Int 100000; Int 2000000000 ] ]

              match DataFrame.evalPipeline [ Derive("p", col "a" .* litInt 100000) ] big with
              | Error(OverflowError _) -> ()
              | other -> failtestf "expected OverflowError, got %A" other

          testCase "int Add at the int32 boundary overflows with a name"
          <| fun _ ->
              let m = tbl [ Field.create "a" IntType ] [ column "a" IntType [ Int 2147483647 ] ]

              match DataFrame.evalPipeline [ Derive("p", col "a" .+ litInt 1) ] m with
              | Error(OverflowError _) -> ()
              | other -> failtestf "expected OverflowError, got %A" other

          testCase "in-range int arithmetic is unchanged"
          <| fun _ ->
              let t = run [ Derive("r", col "salary" .* litInt 2) ] |> okTable
              Expect.equal (cellsOf "r" t) [ Int 200; Int 240; Int 180; Int 180; Null ] "no overflow for small ints"

          testCase "Sum that overflows int32 is a named OverflowError"
          <| fun _ ->
              let big =
                  tbl
                      [ Field.create "g" StringType; Field.create "v" IntType ]
                      [ column "g" StringType [ Str "x"; Str "x"; Str "x" ]
                        column "v" IntType [ Int 2000000000; Int 2000000000; Int 2000000000 ] ]

              match
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [ "g" ],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "v"
                                Weight = None } ]
                        ) ]
                      big
              with
              | Error(OverflowError _) -> ()
              | other -> failtestf "expected Sum OverflowError, got %A" other

          testCase "Float→Int cast of NaN / Infinity / out-of-range is named, not undefined"
          <| fun _ ->
              let mk f =
                  tbl [ Field.create "f" FloatType ] [ column "f" FloatType [ Float f ] ]

              let castInt = [ Derive("i", cast IntType (col "f")) ]

              match DataFrame.evalPipeline castInt (mk (0.0 / 0.0)) with
              | Error(TypeError _) -> ()
              | other -> failtestf "expected TypeError for NaN cast, got %A" other

              match DataFrame.evalPipeline castInt (mk System.Double.PositiveInfinity) with
              | Error(TypeError _) -> ()
              | other -> failtestf "expected TypeError for Infinity cast, got %A" other

              match DataFrame.evalPipeline castInt (mk 5.0e9) with
              | Error(OverflowError _) -> ()
              | other -> failtestf "expected OverflowError for out-of-range cast, got %A" other

          testCase "Float→Int cast of an in-range finite float truncates toward zero"
          <| fun _ ->
              let t =
                  DataFrame.evalPipeline
                      [ Derive("i", cast IntType (col "f")) ]
                      (tbl [ Field.create "f" FloatType ] [ column "f" FloatType [ Float 3.9; Float -2.7 ] ])
                  |> okTable

              Expect.equal (cellsOf "i" t) [ Int 3; Int -2 ] "truncation toward zero, unchanged for in-range"

          // ---- Phase 41: canonical float group-key normalisation ----

          testCase "GroupBy collapses NaN keys into one group and -0.0/0.0 into one"
          <| fun _ ->
              let nan = 0.0 / 0.0

              let t =
                  tbl
                      [ Field.create "k" FloatType; Field.create "v" IntType ]
                      [ column "k" FloatType [ Float nan; Float nan; Float -0.0; Float 0.0 ]
                        column "v" IntType [ Int 1; Int 1; Int 1; Int 1 ] ]

              let g =
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [ "k" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "v"
                                Weight = None } ]
                        ) ]
                      t
                  |> okTable

              // two groups: the NaN bucket (2 rows) and the zero bucket (-0.0 and 0.0 coincide, 2 rows)
              Expect.equal (cellsOf "n" g) [ Int 2; Int 2 ] "NaN→one group, ±0.0→one group"

          testCase "Distinct collapses NaN and ±0.0 deterministically"
          <| fun _ ->
              let nan = 0.0 / 0.0

              let t =
                  tbl
                      [ Field.create "k" FloatType ]
                      [ column "k" FloatType [ Float nan; Float nan; Float 0.0; Float -0.0; Float 1.5 ] ]

              let d = DataFrame.evalPipeline [ Distinct ] t |> okTable
              // distinct rows: one NaN, one zero, one 1.5
              Expect.equal (List.length (cellsOf "k" d)) 3 "NaN dedups to one, ±0.0 dedups to one"

          // ---- Phase 34: incremental evaluation ----

          testCase "evalFrom reuses the prior result when a changed column is dropped + unread"
          <| fun _ ->
              let oldSrc =
                  tbl
                      [ Field.create "a" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1; Int 2 ]; column "c" IntType [ Int 9; Int 9 ] ]

              // pipeline drops c and never reads it
              let pipeline = [ Project [ "a", "a" ] ]
              let prior = DataFrame.evalPipeline pipeline oldSrc |> okTable

              // c's values change; everything else identical
              let newSrc =
                  tbl
                      [ Field.create "a" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1; Int 2 ]; column "c" IntType [ Int 100; Int 200 ] ]

              let incr = DataFrame.evalFrom prior (ColumnValuesChanged "c") pipeline newSrc
              Expect.equal incr (Ok prior) "irrelevant change reuses the prior result"
              Expect.equal incr (DataFrame.evalPipeline pipeline newSrc) "and equals a full recompute"

          testCase "evalFrom recomputes when the changed column is read or emitted"
          <| fun _ ->
              let oldSrc =
                  tbl
                      [ Field.create "a" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1; Int 2 ]; column "c" IntType [ Int 9; Int 9 ] ]

              let pipeline = [ Filter(col "a" .> litInt 0) ] // keeps + reads a, passes c through
              let prior = DataFrame.evalPipeline pipeline oldSrc |> okTable

              let newSrc =
                  tbl
                      [ Field.create "a" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1; Int 2 ]; column "c" IntType [ Int 100; Int 200 ] ]

              // c is in the output (Filter preserves columns) → must recompute, not reuse
              let incr = DataFrame.evalFrom prior (ColumnValuesChanged "c") pipeline newSrc
              Expect.notEqual incr (Ok prior) "c is in the output ⇒ prior is stale"
              Expect.equal incr (DataFrame.evalPipeline pipeline newSrc) "and equals a full recompute"

          testCase "incrementalLaws certify evalFrom ≡ evalPipeline (change- + op-driven) (Phase 34)"
          <| fun _ ->
              let results = Conformance.incrementalLaws 4242 200
              Expect.equal (List.length results) 2 "change-driven + op-driven equivalence reported"

              if results |> List.exists (fun r -> not r.Passed) then
                  let fails =
                      results
                      |> List.filter (fun r -> not r.Passed)
                      |> List.map (fun r -> sprintf "%s — %A" r.Law r.Counterexample)

                  failtestf "incrementalLaws failed:\n%s" (String.concat "\n" fails)

              Expect.equal (Conformance.incrementalLaws 4242 200) results "same seed ⇒ identical report"

          // ---- Phase 77: ColExpr.Param + evaluation environment ----

          testCase "a bound Param evaluates to its Cell (filter driven by a runtime scalar)"
          <| fun _ ->
              let env = Map.ofList [ "threshold", Int 95 ]

              let t =
                  DataFrame.evalPipelineInEnv env [ Filter(col "salary" .> param "threshold") ] people

              match t with
              | Ok t ->
                  Expect.equal (cellsOf "name" t) [ Str "ana"; Str "bob" ] "salary > $threshold (95) keeps ana,bob"
              | Error e -> failtestf "eval failed: %s" (DataFrame.errorString e)

          testCase "an unbound Param is UnboundParam naming the param + the bound set, not a throw"
          <| fun _ ->
              let env = Map.ofList [ "other", Int 1 ]

              match DataFrame.evalPipelineInEnv env [ Filter(col "salary" .> param "threshold") ] people with
              | Error(UnboundParam("threshold", bound)) -> Expect.equal bound [ "other" ] "bound set enumerated"
              | other -> failtestf "expected UnboundParam, got %A" other

          testCase "param-free pipelines evaluate byte-identically through the env-less entry points"
          <| fun _ ->
              let pipeline = [ Filter(col "salary" .> litInt 95) ]
              let viaPlain = DataFrame.evalPipeline pipeline people
              let viaEmptyEnv = DataFrame.evalPipelineInEnv Map.empty pipeline people
              Expect.equal viaEmptyEnv viaPlain "empty-env eval == plain eval"

          testCase "substituting a bound Param with its Lit evaluates identically (env ≡ substitute)"
          <| fun _ ->
              let env = Map.ofList [ "t", Int 100 ]
              let pipeline = [ Filter(col "salary" .>= param "t") ]
              let viaEnv = DataFrame.evalPipelineInEnv env pipeline people
              let viaSubst = DataFrame.evalPipeline (Transform.substitute env pipeline) people
              Expect.equal viaEnv viaSubst "env resolution ≡ literal substitution"

          testCase "Transform.paramsOf derives every referenced param, deduped, stable order"
          <| fun _ ->
              let pipeline =
                  [ Filter(and' (col "salary" .> param "lo") (col "salary" .< param "hi"))
                    Derive("d", col "bonus" .+ param "lo") ] // "lo" reused → deduped

              Expect.equal (Transform.paramsOf pipeline) [ "lo"; "hi" ] "first-occurrence order, deduplicated"

          testCase "Param round-trips the pipeline codec with the canonical $type discipline"
          <| fun _ ->
              let pipeline = [ Filter(col "salary" .> param "threshold") ]
              let once = DataFrameCodec.encodePipeline pipeline
              Expect.stringContains once "\"$type\":\"param\"" "Param carries $type=param"
              Expect.stringContains once "\"name\":\"threshold\"" "param name encoded"

              match DataFrameCodec.decodePipeline once with
              | Ok p2 ->
                  Expect.equal p2 pipeline "decode reproduces the param pipeline"
                  Expect.equal (DataFrameCodec.encodePipeline p2) once "re-encode byte-identical"
              | Error e -> failtestf "decode failed: %s" (ColumnCodec.errorString e)

          testCase "corpus fixture: a filter comparing a col against a param round-trips; param-free is byte-stable"
          <| fun _ ->
              // the additive fixture — a `filter` step whose predicate compares a `col` against a `param`
              let paramPipeline = [ Filter(col "salary" .> param "threshold") ]
              // the param-free companion — proves the codec is byte-unchanged for pre-Phase-77 pipelines
              let plainPipeline = [ Filter(col "salary" .> litInt 95) ]

              let cases: Corpus.Case list =
                  [ { Name = "filter-col-vs-param"
                      Kind = Corpus.RoundTrip
                      Json = DataFrameCodec.encodePipeline paramPipeline
                      Tag = "param" }
                    { Name = "filter-col-vs-lit (byte-stable)"
                      Kind = Corpus.RoundTrip
                      Json = DataFrameCodec.encodePipeline plainPipeline
                      Tag = "param-free" }
                    { Name = "unknown-expr-kind"
                      Kind = Corpus.Reject
                      Json = """[{"$type":"filter","pred":{"$type":"frobnicate"}}]"""
                      Tag = "reject" } ]

              let outcomes = Corpus.runCorpus DataFrameCodec.pipelineCodec cases
              Expect.all outcomes (fun o -> o.Passed) "every corpus case passes"

              match Corpus.coverageGate [ "param"; "param-free"; "reject" ] cases with
              | Ok() -> ()
              | Error m -> failtest m

              // the param-free fixture's wire is exactly what the pre-Phase-77 encoder produced
              Expect.equal
                  (DataFrameCodec.encodePipeline plainPipeline)
                  "[{\"$type\":\"filter\",\"pred\":{\"$type\":\"binary\",\"left\":{\"$type\":\"col\",\"name\":\"salary\"},\"op\":\"gt\",\"right\":{\"$type\":\"lit\",\"cell\":{\"$type\":\"Int\",\"value\":95}}}}]"
                  "param-free pipeline wire is byte-unchanged (additive proof)"

          testCase "paramLaws certify substitution + unbound defect + paramsOf completeness + codec (Phase 77)"
          <| fun _ ->
              let results = Conformance.paramLaws 7714 200
              Expect.equal (List.length results) 5 "four param laws and the decimal guard reported"

              if results |> List.exists (fun r -> not r.Passed) then
                  let fails =
                      results
                      |> List.filter (fun r -> not r.Passed)
                      |> List.map (fun r -> sprintf "%s — %A" r.Law r.Counterexample)

                  failtestf "paramLaws failed:\n%s" (String.concat "\n" fails)

              Expect.equal (Conformance.paramLaws 7714 200) results "same seed ⇒ identical report"

          // ---- Phase 112 — the static output-schema walk ----
          // The walk mirrors the evaluator's schema semantics without evaluating anything, so every
          // case below states the derived answer AND checks it against the schema the reference
          // evaluator actually produced. `Conformance.schemaWalkLaws` does the same over generated
          // pipelines; these pin the individual verbs and the two verdicts by hand.

          testCase "Phase 112 — an empty pipeline is the input schema, closed and fully typed"
          <| fun _ ->
              let k = SchemaWalk.ofPipeline people.Schema []
              Expect.isTrue (SchemaWalk.isClosed k) "nothing happened, so nothing was lost"
              Expect.equal (SchemaWalk.names k) [ "dept"; "name"; "salary"; "bonus" ] "the input's own columns"
              Expect.equal (SchemaWalk.typeOf "salary" k) (Some IntType) "declared types carry through"
              Expect.equal (SchemaWalk.reason k) None "a closed set has nothing to explain"

          testCase "Phase 112 — the row-set verbs and the set ops leave the schema alone"
          <| fun _ ->
              let unchanged =
                  [ Filter(col "salary" .> litInt 95)
                    Transform.sortBy [ "salary", Asc ]
                    Distinct
                    Transform.limit 2 1
                    Union(Embedded people)
                    Intersect(Embedded people)
                    Except(Ref "anything") ]

              for step in unchanged do
                  let k = SchemaWalk.ofPipeline people.Schema [ step ]
                  Expect.isTrue (SchemaWalk.isClosed k) (sprintf "%A drops rows, not columns" step)

                  Expect.equal
                      (SchemaWalk.names k)
                      [ "dept"; "name"; "salary"; "bonus" ]
                      (sprintf "%A leaves the column set alone" step)

          testCase "Phase 469 — the walk types a Union as the evaluator widens it, and leaves a refused pair undecided"
          <| fun _ ->
              let operand (vType: ColumnType) (key: string) (cell: Cell) =
                  tbl
                      [ Field.create "k" StringType; Field.create "v" vType ]
                      [ column "k" StringType [ Str key ]; column "v" vType [ cell ] ]

              let left = operand IntType "a" (Int 1)
              let floats = operand FloatType "b" (Float 2.5)
              let walked = SchemaWalk.ofPipeline left.Schema [ Union(Embedded floats) ]
              let evaluated = DataFrame.evalPipeline [ Union(Embedded floats) ] left |> okTable
              Expect.isTrue (SchemaWalk.isClosed walked) "two closed operands answer a closed union"

              Expect.equal
                  (SchemaWalk.typeOf "v" walked)
                  (Some FloatType)
                  "an int column over a float one is a float column"

              Expect.equal
                  (SchemaWalk.columns walked |> List.map (fun c -> c.Name, c.Type))
                  (evaluated.Schema |> List.map (fun f -> f.Name, Some f.Type))
                  "the walk reads the evaluator's names and types"

              // A pair no column type holds together: the evaluator refuses it, and the walk, which
              // carries no refusal verdict (D26), answers the column with no decided type.
              let bools = operand BoolType "b" (Bool true)
              let refused = SchemaWalk.ofPipeline left.Schema [ Union(Embedded bools) ]

              Expect.isError
                  (DataFrame.evalPipeline [ Union(Embedded bools) ] left)
                  "the evaluator refuses an int beside a bool"

              Expect.equal (SchemaWalk.names refused) [ "k"; "v" ] "the names stay"
              Expect.equal (SchemaWalk.typeOf "v" refused) None "and the refused column's type is undecided"
              Expect.equal (SchemaWalk.typeOf "k" refused) (Some StringType) "a column of one type keeps it"

              // An undeclared right may widen any column, so no type is decided; the names are still
              // the left's, because an answer has them.
              let undeclared = SchemaWalk.ofPipeline left.Schema [ Union(Ref "elsewhere") ]
              Expect.isTrue (SchemaWalk.isClosed undeclared) "the names are the left's whatever the right is"
              Expect.equal (SchemaWalk.columns undeclared |> List.map _.Type) [ None; None ] "no type is decided"

              // A declared right reads as an embedded one.
              let declared =
                  SchemaWalk.ofPipelineFrom
                      (SchemaWalk.ofMap (Map.ofList [ "elsewhere", floats.Schema ]))
                      (SchemaWalk.ofSchema left.Schema)
                      [ Union(Ref "elsewhere") ]

              Expect.equal
                  (SchemaWalk.typeOf "v" declared)
                  (Some FloatType)
                  "a declared right widens as an embedded one"

          testCase
              "Phase 469 — a pipeline query declaring a widening union's LEFT type is refused at registration; the joined type registers"
          <| fun _ ->
              let ints = [ Field.create "k" StringType; Field.create "v" IntType ]
              let floats = [ Field.create "k" StringType; Field.create "v" FloatType ]

              let registered (result: Schema) (right: Schema) : PipelineQuery =
                  { Query =
                      { Id = "unioned"
                        Params = []
                        ResultSchema = result
                        Effect =
                          { Host = ReadsHost
                            Determinism = Effect.network }
                        Source = Ref "left"
                        TimeoutMs = None
                        PageSize = None
                        Where = []
                        OrderBy = [] }
                    Pipeline = [ Union(Ref "right") ]
                    Sources = Map.ofList [ "left", ints; "right", right ] }

              Expect.equal
                  (PipelineQuery.check (registered ints floats))
                  (Error(ResultColumn("v", ResultDisagreement.TypeDiffers(IntType, FloatType))))
                  "the left side's type is not what the evaluator produces"

              Expect.equal (PipelineQuery.check (registered floats floats)) (Ok()) "the joined type is"

              // A pair the evaluator refuses on every frame has no type to declare.
              let bools = [ Field.create "k" StringType; Field.create "v" BoolType ]

              Expect.equal
                  (PipelineQuery.check (registered ints bools))
                  (Error(ResultColumn("v", ResultDisagreement.TypeUndecidable IntType)))
                  "an int beside a bool is undecidable"

          testCase "Phase 112 — Derive names the column, and (Phase 338) states the type its expression decides"
          <| fun _ ->
              let added =
                  SchemaWalk.ofPipeline people.Schema [ Derive("raise", col "salary" .+ litInt 10) ]

              Expect.equal
                  (SchemaWalk.names added)
                  [ "dept"; "name"; "salary"; "bonus"; "raise" ]
                  "the derived name is appended"

              Expect.equal
                  (SchemaWalk.typeOf "raise" added)
                  (Some IntType)
                  "the typer decides an int add, so the walk states it"

              Expect.equal
                  (SchemaWalk.typeOf "p" (SchemaWalk.ofPipeline people.Schema [ Derive("p", param "k") ]))
                  None
                  "a param's cell is the arguments', so the walk cannot state it"

              Expect.isTrue (SchemaWalk.has "raise" added) "the column is KNOWN to exist, and so is its type"

              // Onto an existing name the evaluator retypes IN PLACE, position kept.
              let inPlace = SchemaWalk.ofPipeline people.Schema [ Derive("salary", litInt 1) ]

              Expect.equal
                  (SchemaWalk.names inPlace)
                  [ "dept"; "name"; "salary"; "bonus" ]
                  "an existing name is retyped, not appended"

              Expect.equal (SchemaWalk.typeOf "salary" inPlace) (Some IntType) "and retyped to the literal's type"

              let evaluated = run [ Derive("raise", col "salary" .+ litInt 10) ] |> okTable

              Expect.equal
                  (evaluated.Schema |> List.map (fun (f: Field) -> f.Name))
                  (SchemaWalk.names added)
                  "the evaluator agrees on the names"

          testCase "Phase 112 — Project and GroupBy CLOSE the set; the aggregate types are derived"
          <| fun _ ->
              let grouped =
                  [ GroupBy(
                        [ "dept" ],
                        [ { Name = "tot"
                            Fn = Sum
                            Of = "salary"
                            Weight = None }
                          { Name = "n"
                            Fn = Count
                            Of = "name"
                            Weight = None }
                          { Name = "avg"
                            Fn = Mean
                            Of = "bonus"
                            Weight = None } ]
                    ) ]

              let k = SchemaWalk.ofPipeline people.Schema grouped
              Expect.isTrue (SchemaWalk.isClosed k) "a group-by output is exactly keys + aggregates"
              Expect.equal (SchemaWalk.names k) [ "dept"; "tot"; "n"; "avg" ] "keys then aggregates, in order"
              Expect.equal (SchemaWalk.typeOf "dept" k) (Some StringType) "a key keeps its type"
              Expect.equal (SchemaWalk.typeOf "tot" k) (Some IntType) "Sum keeps the source type"
              Expect.equal (SchemaWalk.typeOf "n" k) (Some IntType) "Count is Int over any source"
              Expect.equal (SchemaWalk.typeOf "avg" k) (Some FloatType) "Mean is Float over any source"
              Expect.isFalse (SchemaWalk.has "salary" k) "and a closed set makes that absence a FACT"

              Expect.equal
                  ((run grouped |> okTable).Schema)
                  [ Field.create "dept" StringType
                    Field.create "tot" IntType
                    Field.create "n" IntType
                    Field.create "avg" FloatType ]
                  "the evaluator produces exactly that schema"

              let projected =
                  SchemaWalk.ofPipeline people.Schema [ Project [ "name", "who"; "salary", "pay" ] ]

              Expect.equal (SchemaWalk.names projected) [ "who"; "pay" ] "renamed, in the listed order"
              Expect.equal (SchemaWalk.typeOf "pay" projected) (Some IntType) "under the source column's type"

          testCase "Phase 112 — Window APPENDS; a colliding As is refused by the evaluator, and the walk still appends"
          <| fun _ ->
              let collide =
                  Window
                      { PartitionBy = [ "dept" ]
                        OrderBy = [ "salary", Asc ]
                        Fn = RowNumber
                        Of = "salary"
                        As = "salary" }

              let k = SchemaWalk.ofPipeline people.Schema [ collide ]

              // Phase 450 (D28): the evaluator refuses the colliding name. The walk carries no
              // refusal verdict, so it appends, and the repeated name marks the refused pipeline.
              Expect.equal
                  (SchemaWalk.names k)
                  [ "dept"; "name"; "salary"; "bonus"; "salary" ]
                  "the walk appends, it does not retype in place as a derive does"

              Expect.isError (run [ collide ]) "and the evaluator refuses the pipeline the walk marks"

              // The three window type families, each pinned to the evaluator's own rule.
              let windowed fn ofCol =
                  SchemaWalk.ofPipeline
                      people.Schema
                      [ Window
                            { PartitionBy = []
                              OrderBy = [ "salary", Asc ]
                              Fn = fn
                              Of = ofCol
                              As = "w" } ]
                  |> SchemaWalk.typeOf "w"

              Expect.equal (windowed CompetitionRank "salary") (Some IntType) "the ranking family is Int"
              Expect.equal (windowed RollingSum "salary") (Some FloatType) "the accumulating family is Float"
              Expect.equal (windowed CumulMax "bonus") (Some FloatType) "the running extremes keep the source type"
              Expect.equal (windowed Lag "dept") (Some StringType) "and so does the shifting pair"

          testCase "Phase 112 — Unpivot closes to idVars + (variable, value)"
          <| fun _ ->
              let melt = [ Unpivot([ "dept"; "name" ], [ "salary" ]) ]
              let k = SchemaWalk.ofPipeline people.Schema melt
              Expect.isTrue (SchemaWalk.isClosed k) "the melted shape is fully determined"
              Expect.equal (SchemaWalk.names k) [ "dept"; "name"; "variable"; "value" ] "idVars then the melted pair"
              Expect.equal (SchemaWalk.typeOf "variable" k) (Some StringType) "the variable column is the column NAME"
              Expect.equal (SchemaWalk.typeOf "value" k) (Some IntType) "the value column takes the first value var"

              Expect.equal
                  ((run melt |> okTable).Schema)
                  [ Field.create "dept" StringType
                    Field.create "name" StringType
                    Field.create "variable" StringType
                    Field.create "value" IntType ]
                  "the evaluator agrees, types included"

          testCase "Phase 112 — Pivot OPENS the set, and only Closed supports a negative verdict"
          <| fun _ ->
              let pivot =
                  Pivot
                      { Index = [ "dept" ]
                        On = "name"
                        Values = "salary"
                        Agg = Sum }

              let k = SchemaWalk.ofPipeline people.Schema [ pivot ]
              Expect.isFalse (SchemaWalk.isClosed k) "the value columns are named by the data"
              Expect.equal (SchemaWalk.names k) [ "dept" ] "the index columns, and only those"

              Expect.stringContains
                  (SchemaWalk.reason k |> Option.defaultValue "")
                  "named by the data"
                  "the reason says what cost the walk its certainty"

              let evaluated =
                  (run [ pivot ] |> okTable).Schema |> List.map (fun (f: Field) -> f.Name)

              Expect.stringContains
                  (String.concat "," evaluated)
                  "ana"
                  "the evaluated output really does carry a per-value column"

              Expect.isFalse
                  (SchemaWalk.has "ana" k)
                  "the walk cannot SEE it — which on an open set means 'not visible', never 'absent'"

              // A Project after an open step closes it again: the output is exactly what is listed.
              let closedAgain =
                  SchemaWalk.ofPipeline people.Schema [ pivot; Project [ "dept", "d" ] ]

              Expect.isTrue (SchemaWalk.isClosed closedAgain) "Project closes however open its input was"
              Expect.equal (SchemaWalk.names closedAgain) [ "d" ] "exactly the listed columns"

          testCase "Phase 112 — a Ref right-hand source: declared keeps it closed, undeclared opens it"
          <| fun _ ->
              let hr: Schema = [ Field.create "name" StringType; Field.create "grade" IntType ]
              let join = Join(Ref "hr", [ "name", "name" ], Inner)

              let declared =
                  SchemaWalk.ofPipelineFrom
                      (SchemaWalk.ofMap (Map.ofList [ "hr", hr ]))
                      (SchemaWalk.ofSchema people.Schema)
                      [ join ]

              Expect.isTrue (SchemaWalk.isClosed declared) "a declared source schema keeps the walk certain"

              Expect.equal
                  (SchemaWalk.names declared)
                  [ "dept"; "name"; "salary"; "bonus"; "name_right"; "grade" ]
                  "left columns, then the right's — a collision taking the evaluator's _right suffix"

              Expect.equal (SchemaWalk.typeOf "grade" declared) (Some IntType) "right column types carry through"

              let undeclared = SchemaWalk.ofPipeline people.Schema [ join ]
              Expect.isFalse (SchemaWalk.isClosed undeclared) "an undeclared Ref is honestly unknown"

              Expect.equal
                  (SchemaWalk.names undeclared)
                  [ "dept"; "name"; "salary"; "bonus" ]
                  "the left is still known — the walk lost the right, not everything"

              Expect.stringContains
                  (SchemaWalk.reason undeclared |> Option.defaultValue "")
                  "no declared schema"
                  "and it names the source it could not resolve"

          testCase "Phase 112 — a filtering join keeps the left schema and reaches no right source"
          <| fun _ ->
              for how in [ Semi; Anti ] do
                  let k =
                      SchemaWalk.ofPipeline people.Schema [ Join(Ref "never-declared", [ "name", "k" ], how) ]

                  Expect.isTrue
                      (SchemaWalk.isClosed k)
                      (sprintf "%A contributes no right columns, so an unknown right costs nothing" how)

                  Expect.equal
                      (SchemaWalk.names k)
                      [ "dept"; "name"; "salary"; "bonus" ]
                      (sprintf "%A is the left schema, unchanged" how)

          testCase "Phase 112 — an OPEN left contributes no right columns at all"
          <| fun _ ->
              let right =
                  tbl
                      [ Field.create "k" StringType; Field.create "v" IntType ]
                      [ column "k" StringType [ Str "eng" ]; column "v" IntType [ Int 1 ] ]

              let k =
                  SchemaWalk.ofPipeline
                      people.Schema
                      [ Pivot
                            { Index = [ "dept" ]
                              On = "name"
                              Values = "salary"
                              Agg = Sum }
                        Join(Embedded right, [ "dept", "k" ], Inner) ]

              Expect.equal
                  (SchemaWalk.names k)
                  [ "dept" ]
                  "while a left name is invisible, every right name is undecidable between x and x_right"

              Expect.stringContains
                  (SchemaWalk.reason k |> Option.defaultValue "")
                  "right-hand output names depend on the left"
                  "and the reason says so rather than silently dropping them"

          testCase "schemaWalkLaws certify the walk against the evaluator's schema (Phase 112)"
          <| fun _ ->
              let results = Conformance.schemaWalkLaws 1121 300
              // Phase 321: and the decimal step's adequacy guard; Phase 411: and the join's unique names;
              // Phase 429: and the metadata the walk carries.
              Expect.equal
                  (List.length results)
                  7
                  "closed-exact, open-sound, types, join names, metadata, non-vacuity, decimal"

              if results |> List.exists (fun r -> not r.Passed) then
                  let fails =
                      results
                      |> List.filter (fun r -> not r.Passed)
                      |> List.map (fun r -> sprintf "%s — %A" r.Law r.Counterexample)

                  failtestf "schemaWalkLaws failed:\n%s" (String.concat "\n" fails)

              Expect.equal (Conformance.schemaWalkLaws 1121 300) results "same seed ⇒ identical report"

          // ---- Phase 101 — the closed-set asymmetries ----

          testCase "Phase 101 — Intersect/Except are multiset ops on the full row; null matches null"
          <| fun _ ->
              let left =
                  tbl
                      [ Field.create "k" IntType; Field.create "v" StringType ]
                      [ column "k" IntType [ Int 1; Int 2; Int 2; Int 3; Null ]
                        column "v" StringType [ Str "a"; Str "b"; Str "b"; Str "c"; Str "z" ] ]

              let right =
                  tbl
                      [ Field.create "k" IntType; Field.create "v" StringType ]
                      [ column "k" IntType [ Int 2; Int 3; Null ]
                        column "v" StringType [ Str "b"; Str "x"; Str "z" ] ]

              let inter = DataFrame.evalPipeline [ Intersect(Embedded right) ] left |> okTable

              Expect.equal (cellsOf "k" inter) [ Int 2; Int 2; Null ] "duplicates survive; Null matches Null"
              Expect.equal (cellsOf "v" inter) [ Str "b"; Str "b"; Str "z" ] "the whole row is the key"

              let exc = DataFrame.evalPipeline [ Except(Embedded right) ] left |> okTable
              Expect.equal (cellsOf "k" exc) [ Int 1; Int 3 ] "rows in A not in B, left order preserved"

              // `· Distinct` recovers the SQL set forms, exactly as it does for Union.
              let interSet =
                  DataFrame.evalPipeline [ Intersect(Embedded right); Distinct ] left |> okTable

              Expect.equal (cellsOf "k" interSet) [ Int 2; Null ] "Intersect · Distinct = SQL INTERSECT"

              // An `Int 1` is not a `Float 1.0` — the same type-tagged token Distinct dedups on.
              let ints = tbl [ Field.create "k" IntType ] [ column "k" IntType [ Int 1 ] ]

              let floats =
                  tbl [ Field.create "k" FloatType ] [ column "k" FloatType [ Float 1.0 ] ]

              Expect.equal
                  (DataFrame.evalPipeline [ Intersect(Embedded floats) ] ints
                   |> okTable
                   |> cellsOf "k")
                  []
                  "Int 1 and Float 1.0 are two values"

              match DataFrame.evalPipeline [ Except(Embedded people) ] left with
              | Error(JoinError m) -> Expect.stringContains m "except" "the verb names itself"
              | other -> failtestf "expected a JoinError on mismatched columns, got %A" other

          testCase "Phase 101 — Semi/Anti keep the left schema, once per row; Semi is NOT Left+filter"
          <| fun _ ->
              // `eng` appears twice on the right, so a `Left` join fans the eng rows out.
              let depts =
                  tbl [ Field.create "dept" StringType ] [ column "dept" StringType [ Str "eng"; Str "eng"; Str "hr" ] ]

              let semi = run [ Join(Embedded depts, [ "dept", "dept" ], Semi) ] |> okTable

              Expect.equal
                  (List.map (fun (f: Field) -> f.Name) semi.Schema)
                  [ "dept"; "name"; "salary"; "bonus" ]
                  "left schema only"

              Expect.equal (cellsOf "name" semi) [ Str "ana"; Str "bob"; Str "el" ] "each matching left row ONCE"

              let anti = run [ Join(Embedded depts, [ "dept", "dept" ], Anti) ] |> okTable
              Expect.equal (cellsOf "name" anti) [ Str "cy"; Str "dee" ] "the unmatched left rows"

              // Anti IS expressible the long way — Left + IsNull on the (suffixed) right key.
              let antiIdiom =
                  run
                      [ Join(Embedded depts, [ "dept", "dept" ], Left)
                        Filter(isNull' (col "dept_right")) ]
                  |> okTable

              Expect.equal (cellsOf "name" antiIdiom) (cellsOf "name" anti) "Anti agrees with the Left+IsNull idiom"

              // Semi is NOT: the fan-out is already baked in and no filter undoes it.
              let semiIdiom =
                  run
                      [ Join(Embedded depts, [ "dept", "dept" ], Left)
                        Filter(not' (isNull' (col "dept_right"))) ]
                  |> okTable

              Expect.equal (List.length (cellsOf "name" semiIdiom)) 6 "Left+filter duplicates per right match"
              Expect.notEqual (cellsOf "name" semiIdiom) (cellsOf "name" semi) "…so it is not a spelling of Semi"

          testCase "Phase 101 — CountDistinct counts distinct present values, host-deterministically"
          <| fun _ ->
              let t =
                  run
                      [ GroupBy(
                            [ "dept" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "salary"
                                Weight = None }
                              { Name = "d"
                                Fn = CountDistinct
                                Of = "salary"
                                Weight = None } ]
                        ) ]
                  |> okTable

              Expect.equal (cellsOf "n" t) [ Int 2; Int 2 ] "Count is unchanged"
              Expect.equal (cellsOf "d" t) [ Int 2; Int 1 ] "sales has 90 twice"

              let distinctOver (table: Table) (column: string) =
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [],
                            [ { Name = "d"
                                Fn = CountDistinct
                                Of = column
                                Weight = None } ]
                        ) ]
                      table
                  |> okTable
                  |> cellsOf "d"

              // nulls are skipped, exactly as Count skips them
              let allNull = tbl [ Field.create "x" IntType ] [ column "x" IntType [ Null; Null ] ]
              Expect.equal (distinctOver allNull "x") [ Int 0 ] "all-null counts 0"

              // NaN collapses to one value and -0.0/0.0 coincide — the canonical token, not host equality
              let nan = System.Double.NaN

              let odd =
                  tbl
                      [ Field.create "f" FloatType ]
                      [ column "f" FloatType [ Float nan; Float nan; Float -0.0; Float 0.0 ] ]

              Expect.equal (distinctOver odd "f") [ Int 2 ] "NaN is one value; -0.0 and 0.0 are one value"

          testCase "Phase 101 — DenseRank equals Rank; CompetitionRank is the gapped SQL RANK()"
          <| fun _ ->
              let scores =
                  tbl [ Field.create "s" IntType ] [ column "s" IntType [ Int 10; Int 10; Int 20; Int 30 ] ]

              let rankWith fn =
                  DataFrame.evalPipeline
                      [ Window
                            { PartitionBy = []
                              OrderBy = [ "s", Asc ]
                              Fn = fn
                              Of = "s"
                              As = "r" } ]
                      scores
                  |> okTable
                  |> cellsOf "r"

              Expect.equal (rankWith Rank) [ Int 1; Int 1; Int 2; Int 3 ] "the legacy Rank is DENSE"
              Expect.equal (rankWith DenseRank) (rankWith Rank) "DenseRank is the explicit spelling"

              Expect.equal
                  (rankWith CompetitionRank)
                  [ Int 1; Int 1; Int 3; Int 4 ]
                  "CompetitionRank skips by the tied block's size"

          testCase "Phase 101 — NTile distributes evenly, big buckets first; n < 1 is a named error"
          <| fun _ ->
              let five =
                  tbl [ Field.create "s" IntType ] [ column "s" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5 ] ]

              let ntileSpec n =
                  Window
                      { PartitionBy = []
                        OrderBy = [ "s", Asc ]
                        Fn = NTile n
                        Of = "s"
                        As = "b" }

              let ntile n =
                  DataFrame.evalPipeline [ ntileSpec n ] five |> okTable |> cellsOf "b"

              Expect.equal (ntile 2) [ Int 1; Int 1; Int 1; Int 2; Int 2 ] "5 rows / 2 buckets = 3 then 2"
              Expect.equal (ntile 5) [ Int 1; Int 2; Int 3; Int 4; Int 5 ] "one row each"
              Expect.equal (ntile 7) [ Int 1; Int 2; Int 3; Int 4; Int 5 ] "more buckets than rows leaves a tail empty"

              match DataFrame.evalPipeline [ ntileSpec 0 ] five with
              | Error(TypeError m) -> Expect.stringContains m "ntile" "the error names the fn"
              | other -> failtestf "expected a TypeError for 0 buckets, got %A" other

          testCase "Phase 101 — CumulMax/CumulMin carry nulls forward; RollingSum shares the window"
          <| fun _ ->
              let v =
                  tbl [ Field.create "v" IntType ] [ column "v" IntType [ Null; Int 3; Int 1; Int 5; Null; Int 2 ] ]

              let windowed fn =
                  DataFrame.evalPipeline
                      [ Window
                            { PartitionBy = []
                              OrderBy = []
                              Fn = fn
                              Of = "v"
                              As = "w" } ]
                      v
                  |> okTable

              let maxT = windowed CumulMax
              Expect.equal (cellsOf "w" maxT) [ Null; Int 3; Int 3; Int 5; Int 5; Int 5 ] "running max, nulls carried"

              Expect.equal
                  (maxT.Schema |> List.tryFind (fun f -> f.Name = "w"))
                  (Some(Field.create "w" IntType))
                  "the running extreme keeps the source type"

              Expect.equal (windowed CumulMin |> cellsOf "w") [ Null; Int 3; Int 1; Int 1; Int 1; Int 1 ] "running min"

              Expect.equal
                  (windowed RollingSum |> cellsOf "w")
                  [ Null; Float 3.0; Float 4.0; Float 9.0; Float 6.0; Float 7.0 ]
                  "trailing 3-window total over present values"

              Expect.equal
                  (windowed RollingMean |> cellsOf "w" |> List.item 3)
                  (Float 3.0)
                  "RollingMean is unchanged — the same window"

          // ---- Phase 557 (D43): the power functions ----
          testCase
              "Phase 557 — Pow under an integer exponent is the pinned routine, bit for bit the repeated-multiplication spelling up to the cube; the tables answer before the host"
          <| fun _ ->
              let one = tbl [ Field.create "x" IntType ] [ column "x" IntType [ Int 0 ] ]

              let scalar e =
                  DataFrame.evalPipeline [ Derive("r", e) ] one
                  |> okTable
                  |> cellsOf "r"
                  |> List.head

              let refused e =
                  match DataFrame.evalPipeline [ Derive("r", e) ] one with
                  | Error e -> e
                  | Ok _ -> failtestf "expected a refusal of %A" e

              let pow a b = ApplyFn(Pow, [ Lit a; Lit b ])

              // The exact int routine, and its overflow refused by name as `Mul`'s is.
              Expect.equal (scalar (pow (Int 2) (Int 10))) (Int 1024) "2^10"
              Expect.equal (scalar (pow (Int -3) (Int 3))) (Int -27) "(-3)^3"
              Expect.equal (scalar (pow (Int 0) (Int 0))) (Int 1) "0^0 is 1"
              Expect.equal (scalar (pow (Int 7) (Int 1))) (Int 7) "x^1 is x"
              Expect.equal (scalar (pow (Int 46340) (Int 2))) (Int 2147395600) "the largest square in the band"

              match refused (pow (Int 2) (Int 31)) with
              | OverflowError d -> Expect.stringContains d "pow overflowed int32" "the overflow names pow"
              | other -> failtestf "expected an OverflowError, got %A" other

              match refused (pow (Int 50000) (Int 3)) with
              | OverflowError _ -> ()
              | other -> failtestf "expected an OverflowError for a base square past the band, got %A" other

              // A negative int exponent is the float reciprocal; a zero base under one is Null.
              Expect.equal (scalar (pow (Int 2) (Int -1))) (Float 0.5) "2^-1"
              Expect.equal (scalar (pow (Int 0) (Int -2))) Null "0^-2 is Null, as 1/0 is"
              Expect.equal (scalar (pow (Float 0.0) (Int -1))) Null "0.0^-1 is Null"
              Expect.equal (scalar (pow (Float 4.0) (Int -2))) (Float 0.0625) "4.0^-2"

              // The routine's cells ARE the repeated-multiplication spelling's up to the cube, and the
              // evaluator's reciprocal of the square for -2 — on every float, awkward ones included
              // (`1e-300` squares to zero: the spelling's `Div` by zero is `Null`, and so is the power).
              // A `Float` cell compares by value, which on these finite values is by bits.
              for x in
                  [ 1.1
                    0.3
                    7.0 / 3.0
                    1e-300
                    123456.789
                    -2.5
                    System.Math.PI
                    1.0000000000000002 ] do
                  let x2 = litFloat x

                  Expect.equal (scalar (pow (Float x) (Int 2))) (scalar (x2 .* x2)) (sprintf "x^2 is x*x at %g" x)

                  Expect.equal
                      (scalar (pow (Float x) (Int 3)))
                      (scalar (x2 .* x2 .* x2))
                      (sprintf "x^3 is (x*x)*x at %g" x)

                  Expect.equal
                      (scalar (pow (Float x) (Int -2)))
                      (scalar (litFloat 1.0 ./ (x2 .* x2)))
                      (sprintf "x^-2 is 1/(x*x) at %g" x)

                  Expect.equal (scalar (pow (Float x) (Int 1))) (Float x) (sprintf "x^1 is x at %g" x)
                  Expect.equal (scalar (pow (Float x) (Int 0))) (Float 1.0) (sprintf "x^0 is 1 at %g" x)

              Expect.equal
                  (scalar (pow (Float 1e-300) (Int -2)))
                  Null
                  "a square that underflowed to zero has no reciprocal"

              // The int routine and the float routine agree wherever the int one answers: every
              // product under the band is exact in a double.
              for b in -7 .. 7 do
                  for n in 0..9 do
                      match scalar (pow (Int b) (Int n)) with
                      | Int r -> Expect.equal (float r) (DataFrame.powInt (float b) n) (sprintf "%d^%d" b n)
                      | other -> failtestf "%d^%d answered %A" b n other

              // A NaN answer, which no `Expect.equal` can see (NaN equals nothing).
              let isNaN (what: string) (c: Cell) =
                  match c with
                  | Float f when System.Double.IsNaN f -> ()
                  | other -> failtestf "%s: expected NaN, got %A" what other

              // The float path: the table first, then the pinned `Elementary.pow` (Phase 594, D54).
              Expect.equal (scalar (pow (Float 0.0) (Float 0.0))) (Float 1.0) "0.0^0.0 is 1"
              isNaN "1^NaN is NaN: a NaN propagates" (scalar (pow (Float 1.0) (Float System.Double.NaN)))
              isNaN "NaN^0 is NaN" (scalar (pow (Float System.Double.NaN) (Float 0.0)))
              isNaN "NaN under an int exponent is NaN" (scalar (pow (Float System.Double.NaN) (Int 0)))
              Expect.equal (scalar (pow (Float 1.0) (Float 2.5))) (Float 1.0) "1^y is 1"

              Expect.equal
                  (scalar (pow (Float -1.0) (Float System.Double.PositiveInfinity)))
                  (Float 1.0)
                  "(-1)^Inf is 1"

              Expect.equal (scalar (pow (Float 0.0) (Float -1.0))) Null "0^-1.0 is Null"

              Expect.equal
                  (scalar (pow (Float -8.0) (Float(1.0 / 3.0))))
                  Null
                  "a negative base under a non-integer exponent is Null"

              Expect.equal
                  (scalar (pow (Float -2.0) (Float 2.0)))
                  (Float 4.0)
                  "a negative base under an integral float exponent is the routine's"

              Expect.equal (scalar (pow (Float 2.0) (Float 0.5))) (Float(sqrt 2.0)) "pow(x, 1/2) is the root"

              Expect.equal (scalar (pow (Float 2.0) (Float 0.3))) (Float(Elementary.pow 2.0 0.3)) "the pinned pow"

              Expect.equal
                  (scalar (pow (Int 2) (Float 0.3)))
                  (scalar (pow (Float 2.0) (Float 0.3)))
                  "an int base promotes"

              Expect.equal (scalar (pow (Float 2.0) Null)) Null "null propagates"
              Expect.equal (scalar (pow Null (Int 2))) Null "null propagates"

              match refused (pow (Cell.decimal "2" |> Option.get) (Int 2)) with
              | TypeError d -> Expect.stringContains d "pow of a decimal" "a decimal is refused by name"
              | other -> failtestf "expected a TypeError, got %A" other

              match refused (pow (Str "2") (Int 2)) with
              | TypeError _ -> ()
              | other -> failtestf "expected a TypeError, got %A" other

              // Exp: the table's two edges, then the pinned `Elementary.exp` (D54).
              let exp' c = ApplyFn(Exp, [ Lit c ])
              Expect.equal (scalar (exp' (Float 0.0))) (Float 1.0) "exp 0"
              Expect.equal (scalar (exp' (Float 710.0))) (Float System.Double.PositiveInfinity) "exp overflow is Inf"
              Expect.equal (scalar (exp' (Float -746.0))) (Float 0.0) "exp underflow is 0"
              isNaN "exp NaN" (scalar (exp' (Float System.Double.NaN)))
              Expect.equal (scalar (exp' (Int 1))) (Float(Elementary.exp 1.0)) "the pinned exp"
              Expect.equal (scalar (exp' Null)) Null "null propagates"

              // Ln and Log10: Null at zero and below, 0 at one, Inf at Inf, then the pinned routines (D54).
              let ln c = ApplyFn(Ln, [ Lit c ])
              let log10' c = ApplyFn(Log10, [ Lit c ])
              Expect.equal (scalar (ln (Float 1.0))) (Float 0.0) "ln 1"
              Expect.equal (scalar (ln (Float 0.0))) Null "ln 0 is Null"
              Expect.equal (scalar (ln (Float -1.0))) Null "ln of a negative is Null"

              Expect.equal
                  (scalar (ln (Float System.Double.PositiveInfinity)))
                  (Float System.Double.PositiveInfinity)
                  "ln Inf"

              isNaN "ln NaN" (scalar (ln (Float System.Double.NaN)))
              Expect.equal (scalar (ln (Int 10))) (Float(Elementary.ln 10.0)) "the pinned ln"
              Expect.equal (scalar (log10' (Float 1000.0))) (Float 3.0) "the pinned log10 is exact at a power of ten"
              Expect.equal (scalar (log10' (Float 2.5))) (Float(Elementary.log10 2.5)) "the pinned log10"
              Expect.equal (scalar (log10' (Int 0))) Null "log10 0 is Null"

              match refused (ln (Cell.decimal "2" |> Option.get)) with
              | TypeError d -> Expect.stringContains d "ln of a decimal" "a decimal is refused by name"
              | other -> failtestf "expected a TypeError, got %A" other

              // The reference row evaluator and the compiled derive answer the same bits.
              for e in
                  [ pow (Float 1.1) (Int 7)
                    pow (Float 1.1) (Float 2.3)
                    exp' (Float 2.5)
                    ln (Float 2.5)
                    log10' (Float 2.5) ] do
                  Expect.equal
                      (DataFrame.evalExprInRow Map.empty [] [] e)
                      (Ok(scalar e))
                      (sprintf "the row evaluator and the derive agree on %A" e)

          testCase
              "Phase 557, Phase 594 — every scalar function is pinned; the schema walk carries a declared HostRounded mark along the lineage, types a power by its literal exponent, and reports each discrete decision a host-rounded value reaches"
          <| fun _ ->
              let schema =
                  [ Field.create "x" FloatType
                    Field.create "n" IntType
                    Field.create "g" StringType ]

              // Since Phase 594 (D54) no scalar function produces a host-rounded value, so the mark
              // enters where a caller declares it: `h` is an input column marked host-rounded, the
              // seam a registered host function stands on.
              let marked =
                  match SchemaWalk.ofSchema (schema @ [ Field.create "h" FloatType ]) with
                  | SchemaKnowledge.Closed cs ->
                      SchemaKnowledge.Closed(
                          cs
                          |> List.map (fun c ->
                              if c.Name = "h" then
                                  ColumnKnowledge.withExactness Exactness.HostRounded c
                              else
                                  c)
                      )
                  | other -> failtestf "an input schema walks closed: %A" other

              let walk pipeline =
                  SchemaWalk.ofPipelineFrom SchemaWalk.noSources marked pipeline

              let markOf name k = SchemaWalk.exactnessOf name k
              let pinned = Some Exactness.Pinned
              let rounded = Some Exactness.HostRounded

              let derives =
                  [ Derive("sq", ApplyFn(Pow, [ col "x"; litInt 2 ]))
                    Derive("pn", ApplyFn(Pow, [ col "x"; col "n" ]))
                    Derive("pf", ApplyFn(Pow, [ col "x"; cast FloatType (col "n") ]))
                    Derive("e", ApplyFn(Exp, [ col "x" ]))
                    Derive("l", ApplyFn(Ln, [ col "x" .+ litFloat 1.0 ]))
                    Derive("l10", ApplyFn(Log10, [ col "n" ]))
                    Derive("eh", ApplyFn(Exp, [ col "h" ]))
                    Derive("viaH", col "h" .* litFloat 2.0)
                    Derive("cased", Case([ col "n" .> litInt 0, col "x" ], col "h"))
                    Derive("isn", isNull' (col "h"))
                    Derive("plain", col "x" .+ litFloat 1.0) ]

              let k = walk derives
              Expect.equal (markOf "x" k) pinned "an input column is pinned"
              Expect.equal (markOf "h" k) rounded "an input column declared host-rounded keeps its mark"
              Expect.equal (markOf "sq" k) pinned "an integer-literal power is pinned"
              Expect.equal (markOf "pn" k) pinned "a power under an int column is pinned"
              Expect.equal (markOf "pf" k) pinned "a power under a float exponent is pinned (D54)"
              Expect.equal (markOf "e" k) pinned "exp is pinned (D54)"
              Expect.equal (markOf "l" k) pinned "ln is pinned (D54)"
              Expect.equal (markOf "l10" k) pinned "log10 is pinned (D54)"
              Expect.equal (markOf "eh" k) rounded "a pinned function over a host-rounded column carries the mark"
              Expect.equal (markOf "viaH" k) rounded "the mark rides the lineage"
              Expect.equal (markOf "cased" k) rounded "an arm drawn from a host-rounded column marks the case"
              Expect.equal (markOf "isn" k) rounded "a boolean over a host-rounded value carries the mark"
              Expect.equal (markOf "plain" k) pinned "a pipeline step reading no such value is pinned"
              Expect.equal (markOf "absent" k) None "an absent column has no mark"

              Expect.isTrue
                  (SchemaWalk.ofPipeline schema derives.[0..5]
                   |> SchemaWalk.columns
                   |> List.forall (fun c -> c.Exactness = Exactness.Pinned))
                  "over a pinned schema every power and transcendental column is pinned"

              // The typer: a literal exponent decides a power's type by its sign.
              Expect.equal (SchemaWalk.typeOf "sq" k) (Some FloatType) "a float base is a float"
              Expect.equal (SchemaWalk.typeOf "pn" k) (Some FloatType) "a float base under an int column is a float"

              let ints =
                  walk
                      [ Derive("a", ApplyFn(Pow, [ col "n"; litInt 2 ]))
                        Derive("b", ApplyFn(Pow, [ col "n"; litInt -1 ]))
                        Derive("c", ApplyFn(Pow, [ col "n"; col "n" ])) ]

              Expect.equal
                  (SchemaWalk.typeOf "a" ints)
                  (Some IntType)
                  "an int base under a non-negative literal is an int"

              Expect.equal
                  (SchemaWalk.typeOf "b" ints)
                  (Some FloatType)
                  "an int base under a negative literal is a float"

              Expect.equal (SchemaWalk.typeOf "c" ints) None "an int base under an int column is the cells' to decide"

              // The verbs carry the mark along: a rename, a group, a window, an unpivot, a union.
              let carried =
                  walk (
                      derives
                      @ [ Project [ "g", "g"; "h", "ee"; "x", "x" ]
                          GroupBy(
                              [ "g" ],
                              [ { Name = "s"
                                  Fn = Sum
                                  Of = "ee"
                                  Weight = None }
                                { Name = "c"
                                  Fn = Count
                                  Of = "ee"
                                  Weight = None }
                                { Name = "cd"
                                  Fn = CountDistinct
                                  Of = "ee"
                                  Weight = None }
                                { Name = "mx"
                                  Fn = Max
                                  Of = "x"
                                  Weight = None } ]
                          ) ]
                  )

              Expect.equal (markOf "s" carried) rounded "a sum over a host-rounded column"
              Expect.equal (markOf "c" carried) pinned "a count is pinned: presence is the table's"
              Expect.equal (markOf "cd" carried) rounded "a distinct count is a decision over the values"
              Expect.equal (markOf "mx" carried) pinned "an aggregate over a pinned column"

              let windowed =
                  walk (
                      derives
                      @ [ Window
                              { PartitionBy = [ "g" ]
                                OrderBy = [ "x", Asc ]
                                Fn = Lag
                                Of = "h"
                                As = "prev" }
                          Window
                              { PartitionBy = [ "g" ]
                                OrderBy = [ "h", Asc ]
                                Fn = RowNumber
                                Of = "x"
                                As = "rn" }
                          Window
                              { PartitionBy = [ "g" ]
                                OrderBy = [ "x", Asc ]
                                Fn = RowNumber
                                Of = "x"
                                As = "rnp" } ]
                  )

              Expect.equal (markOf "prev" windowed) rounded "a lag of a host-rounded column"
              Expect.equal (markOf "rn" windowed) rounded "a row number ordered by a host-rounded key"
              Expect.equal (markOf "rnp" windowed) pinned "a row number over pinned keys"

              let melted = walk (derives @ [ Unpivot([ "g" ], [ "x"; "h" ]) ])
              Expect.equal (markOf "value" melted) rounded "an unpivot holding a host-rounded column"
              Expect.equal (markOf "variable" melted) pinned "the unpivot's names are pinned"

              let unioned =
                  SchemaWalk.ofPipeline
                      [ Field.create "x" FloatType ]
                      [ Union(Embedded(tbl [ Field.create "x" FloatType ] [ column "x" FloatType [ Float 1.0 ] ])) ]

              Expect.equal (markOf "x" unioned) pinned "a union of two pinned columns"

              // The decisions (choice (c)): admitted, and each reported with its step and operand.
              let decisions =
                  SchemaWalk.hostRoundedDecisionsFrom
                      SchemaWalk.noSources
                      marked
                      [ Derive("e", ApplyFn(Exp, [ col "h" ]))
                        Filter(col "e" .> litFloat 1.0)
                        Derive("r", ApplyFn(Round, [ col "e" ]))
                        Derive("i", cast IntType (ApplyFn(Ln, [ col "h" ])))
                        Derive("f", cast FloatType (col "e"))
                        Transform.sortBy [ "e", Desc ]
                        GroupBy(
                            [ "g" ],
                            [ { Name = "cd"
                                Fn = CountDistinct
                                Of = "e"
                                Weight = None } ]
                        ) ]

              Expect.equal
                  decisions
                  [ { Step = 1
                      Verb = "filter"
                      Operand = "e" }
                    { Step = 2
                      Verb = "round"
                      Operand = "e" }
                    { Step = 3
                      Verb = "cast int"
                      Operand = "h" }
                    { Step = 5
                      Verb = "sort key"
                      Operand = "e" }
                    { Step = 6
                      Verb = "count-distinct"
                      Operand = "e" } ]
                  "every decision, in pipeline order; a cast to float is none"

              Expect.isEmpty
                  (SchemaWalk.hostRoundedDecisions
                      schema
                      [ Derive("sq", ApplyFn(Pow, [ col "x"; litInt 2 ]))
                        Filter(col "sq" .> litFloat 1.0)
                        Transform.sortBy [ "sq", Desc ] ])
                  "a pinned pipeline reports no decision"

              Expect.isEmpty
                  (SchemaWalk.hostRoundedDecisions
                      schema
                      [ Derive("e", ApplyFn(Exp, [ col "x" ]))
                        Filter(col "e" .> litFloat 1.0)
                        Derive("i", cast IntType (ApplyFn(Ln, [ col "x" ])))
                        Derive("p", ApplyFn(Pow, [ col "x"; litFloat 0.5 ]))
                        Transform.sortBy [ "p", Desc ] ])
                  "the transcendentals and a float power reach no host-rounded decision (D54)"

              // Admitted, never refused: the pipeline with every decision evaluates.
              let table =
                  tbl
                      schema
                      [ column "x" FloatType [ Float 1.5; Float 0.5 ]
                        column "n" IntType [ Int 2; Int 3 ]
                        column "g" StringType [ Str "a"; Str "b" ] ]

              match
                  DataFrame.evalPipeline
                      [ Derive("e", ApplyFn(Exp, [ col "x" ]))
                        Filter(col "e" .> litFloat 1.0)
                        Derive("r", ApplyFn(Round, [ col "e" ]))
                        Transform.sortBy [ "e", Desc ]
                        Distinct ]
                      table
              with
              | Ok t -> Expect.equal (cellsOf "e" t |> List.length) 2 "both rows pass"
              | Error e -> failtestf "a reported decision is admitted, but the evaluator refused: %A" e

          testCase "Phase 101 — Sqrt is Null below zero; Least/Greatest propagate null; IndexOf is 0-based"
          <| fun _ ->
              let one = tbl [ Field.create "x" IntType ] [ column "x" IntType [ Int 0 ] ]

              let scalar e =
                  DataFrame.evalPipeline [ Derive("r", e) ] one |> okTable |> cellsOf "r"

              Expect.equal (scalar (ApplyFn(Sqrt, [ litFloat 9.0 ]))) [ Float 3.0 ] "sqrt 9 = 3"
              Expect.equal (scalar (ApplyFn(Sqrt, [ litInt 2 ]))) [ Float(sqrt 2.0) ] "int promotes to float"
              Expect.equal (scalar (ApplyFn(Sqrt, [ litInt -4 ]))) [ Null ] "a negative root is Null, never NaN"
              Expect.equal (scalar (ApplyFn(Sqrt, [ litNull ]))) [ Null ] "null propagates"

              match DataFrame.evalPipeline [ Derive("r", ApplyFn(Sqrt, [ litStr "x" ])) ] one with
              | Error(TypeError _) -> ()
              | other -> failtestf "expected a TypeError for sqrt of a string, got %A" other

              let clamped fn =
                  run [ Derive("r", ApplyFn(fn, [ col "salary"; litInt 95 ])) ]
                  |> okTable
                  |> cellsOf "r"

              Expect.equal (clamped Greatest) [ Int 100; Int 120; Int 95; Int 95; Null ] "greatest is a floor"
              Expect.equal (clamped Least) [ Int 95; Int 95; Int 90; Int 90; Null ] "least is a ceiling"

              Expect.equal (scalar (ApplyFn(Greatest, [ litInt 1; litInt 9; litInt 4 ]))) [ Int 9 ] "variadic"

              Expect.equal
                  (run [ Derive("r", ApplyFn(IndexOf, [ col "name"; litStr "e" ])) ]
                   |> okTable
                   |> cellsOf "r")
                  [ Int -1; Int -1; Int -1; Int 1; Int 0 ]
                  "0-based, -1 when absent"

              Expect.equal (scalar (ApplyFn(IndexOf, [ litStr "abc"; litStr "" ]))) [ Int 0 ] "an empty needle is 0"

              // The composition the 0-based pin exists for.
              Expect.equal
                  (scalar (
                      ApplyFn(
                          Substr,
                          [ litStr "key=value"
                            ApplyFn(IndexOf, [ litStr "key=value"; litStr "=" ])
                            litInt 1 ]
                      )
                  ))
                  [ Str "=" ]
                  "IndexOf feeds Substr directly"

          testCase "Phase 101 — every new wire form round-trips; existing wire is byte-unchanged"
          <| fun _ ->
              let p =
                  [ Intersect(Embedded people)
                    Except(Embedded people)
                    Join(Embedded people, [ "dept", "dept" ], Semi)
                    Join(Embedded people, [ "dept", "dept" ], Anti)
                    GroupBy(
                        [ "dept" ],
                        [ { Name = "d"
                            Fn = CountDistinct
                            Of = "salary"
                            Weight = None } ]
                    )
                    Window
                        { PartitionBy = []
                          OrderBy = [ "salary", Asc ]
                          Fn = DenseRank
                          Of = "salary"
                          As = "a" }
                    Window
                        { PartitionBy = []
                          OrderBy = [ "salary", Asc ]
                          Fn = CompetitionRank
                          Of = "salary"
                          As = "b" }
                    Window
                        { PartitionBy = []
                          OrderBy = [ "salary", Asc ]
                          Fn = NTile 4
                          Of = "salary"
                          As = "c" }
                    Window
                        { PartitionBy = []
                          OrderBy = []
                          Fn = CumulMax
                          Of = "salary"
                          As = "d" }
                    Window
                        { PartitionBy = []
                          OrderBy = []
                          Fn = CumulMin
                          Of = "salary"
                          As = "e" }
                    Window
                        { PartitionBy = []
                          OrderBy = []
                          Fn = RollingSum
                          Of = "salary"
                          As = "f" }
                    Derive("g", ApplyFn(Sqrt, [ col "bonus" ]))
                    Derive("h", ApplyFn(Least, [ col "salary"; litInt 1 ]))
                    Derive("i", ApplyFn(Greatest, [ col "salary"; litInt 1 ]))
                    Derive("j", ApplyFn(IndexOf, [ col "name"; litStr "e" ])) ]

              let bytes = DataFrameCodec.encodePipeline p

              match DataFrameCodec.decodePipeline bytes with
              | Error e -> failtestf "round-trip decode failed: %s" (ColumnCodec.errorString e)
              | Ok p2 ->
                  Expect.equal p2 p "tree-identical"
                  Expect.equal (DataFrameCodec.encodePipeline p2) bytes "byte-identical"

              // ADDITIVE PROOF — a non-NTile window step carries no "n" key, so its wire is exactly
              // what the pre-Phase-101 encoder produced, save for the `0.28.0` frame-ordering member
              // rename (`col` → `column`, D48) that is not this test's subject.
              Expect.equal
                  (DataFrameCodec.encodePipeline
                      [ Window
                            { PartitionBy = [ "dept" ]
                              OrderBy = [ "salary", Desc ]
                              Fn = Rank
                              Of = "salary"
                              As = "rk" } ])
                  "[{\"$type\":\"window\",\"as\":\"rk\",\"fn\":\"rank\",\"of\":\"salary\",\"orderBy\":[{\"column\":\"salary\",\"dir\":\"desc\"}],\"partitionBy\":[\"dept\"]}]"
                  "a non-ntile window step still carries no \"n\" key"

              Expect.stringContains
                  (DataFrameCodec.encodePipeline
                      [ Window
                            { PartitionBy = []
                              OrderBy = []
                              Fn = NTile 4
                              Of = "salary"
                              As = "b" } ])
                  "\"n\":4"
                  "…and the bucket count appears only for ntile"

          testCase "Phase 101 — the decode rosters enumerate the new vocabulary; ntile needs its n"
          <| fun _ ->
              let roster json =
                  match DataFrameCodec.decodePipeline json with
                  | Error(UnknownTag(_, expected)) -> expected
                  | other -> failtestf "expected an UnknownType, got %A" other

              let steps = roster """[{"$type":"frobnicate"}]"""
              Expect.contains steps "intersect" "the step roster gained intersect"
              Expect.contains steps "except" "the step roster gained except"

              let joins =
                  roster """[{"$type":"join","source":{"schema":[],"columns":[]},"on":[],"how":"frob"}]"""

              Expect.contains joins "semi" "the join roster gained semi"
              Expect.contains joins "anti" "the join roster gained anti"

              let windows =
                  roster """[{"$type":"window","partitionBy":[],"orderBy":[],"fn":"frob","of":"x","as":"y"}]"""

              Expect.contains windows "ntile" "the window roster gained ntile"
              Expect.contains windows "denseRank" "the window roster gained denseRank"
              Expect.contains windows "competitionRank" "the window roster gained competitionRank"
              Expect.contains windows "rollingSum" "the window roster gained rollingSum"

              let aggs =
                  roster """[{"$type":"groupBy","keys":[],"aggs":[{"name":"a","fn":"frob","of":"x"}]}]"""

              Expect.contains aggs "countDistinct" "the aggregate roster gained countDistinct"

              let scalars =
                  roster """[{"$type":"filter","pred":{"$type":"apply","fn":"frob","args":[]}}]"""

              Expect.contains scalars "sqrt" "the scalar roster gained sqrt"
              Expect.contains scalars "indexOf" "the scalar roster gained indexOf"
              Expect.contains scalars "pow" "the scalar roster gained pow (Phase 557)"
              Expect.contains scalars "log10" "the scalar roster gained log10 (Phase 557)"
              Expect.contains scalars "dateTrunc" "the scalar roster gained dateTrunc (Phase 866)"

              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"window","partitionBy":[],"orderBy":[],"fn":"ntile","of":"x","as":"y"}]"""
              with
              | Error(MissingField "n") -> ()
              | other -> failtestf "expected MissingField n, got %A" other

          testCase "Phase 101 — Except is a full-row step, so incremental reuse must not fire"
          <| fun _ ->
              let mk (c: Cell list) =
                  tbl
                      [ Field.create "a" IntType; Field.create "b" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1; Int 2 ]
                        column "b" IntType [ Int 0; Int 0 ]
                        column "c" IntType c ]

              let blocked =
                  tbl
                      [ Field.create "a" IntType; Field.create "b" IntType; Field.create "c" IntType ]
                      [ column "a" IntType [ Int 1 ]
                        column "b" IntType [ Int 0 ]
                        column "c" IntType [ Int 9 ] ]

              let pipeline = [ Except(Embedded blocked); Project [ "a", "a" ] ]
              let oldSrc = mk [ Int 9; Int 9 ]
              let newSrc = mk [ Int 7; Int 9 ]

              let prior = DataFrame.evalPipeline pipeline oldSrc |> okTable
              Expect.equal (cellsOf "a" prior) [ Int 2 ] "row 1 is excepted while c = 9"

              // `c` is neither read by the pipeline nor present in the prior output — the exact shape
              // the reuse short-circuit fires on. It must NOT fire here.
              let viaIncr =
                  DataFrame.evalFrom prior (ColumnValuesChanged "c") pipeline newSrc |> okTable

              let viaFull = DataFrame.evalPipeline pipeline newSrc |> okTable
              Expect.equal (cellsOf "a" viaFull) [ Int 1; Int 2 ] "changing c un-blocks row 1"
              Expect.equal (cellsOf "a" viaIncr) (cellsOf "a" viaFull) "incremental agrees with full"
              Expect.notEqual (cellsOf "a" viaIncr) (cellsOf "a" prior) "the prior result was NOT reused" ]

// ---- Phase 323 — the streamed GroupBy aggregates, held to `Column.aggregate` ----

/// Two cells equal to the bit: a float by its IEEE bits (so `-0.0` is not `0.0`, and a sum that
/// differs in its last bit is a different answer), every other cell structurally.
let private sameCell (a: Cell) (b: Cell) : bool =
    match a, b with
    | Float x, Float y -> System.BitConverter.DoubleToInt64Bits x = System.BitConverter.DoubleToInt64Bits y
    | _ -> a = b

/// Phase 404 — the one NaN an aggregate or window answer leaves the evaluator with: `Double.NaN`'s
/// bit pattern, whatever payload or sign the arithmetic produced. Stated here, independently of the
/// product's helper, so the oracles below say what the answer must be rather than what it is.
let private canonicalNaNCell (c: Cell) : Cell =
    match c with
    | Float x when System.Double.IsNaN x -> Float System.Double.NaN
    | _ -> c

/// One drawn case of the differential law: a column type, its cells, and a group per row.
type private AggCase =
    { Ty: ColumnType
      Cells: Cell[]
      Groups: int
      GroupOf: int[] }

let private allAggFns =
    [ Count; Sum; Mean; Min; Max; First; Last; Median; StdDev; CountDistinct ]

/// The cell pool of one column type, at one of three edges: ordinary values, values at the edge
/// of the range (int32's ends, floats near the top of the double range, a decimal past it), and
/// cells OUTSIDE the column's type (which `Column.aggregate` refuses by name).
let private drawCell (rng: System.Random) (ty: ColumnType) (edge: int) : Cell =
    let pick (xs: Cell[]) = xs[rng.Next xs.Length]

    match ty with
    | IntType ->
        match edge with
        | 1 ->
            pick
                [| Null
                   Int System.Int32.MaxValue
                   Int(System.Int32.MaxValue - 1)
                   Int System.Int32.MinValue
                   Int 1 |]
        | 2 -> pick [| Null; Int 3; Int -2; Float 1.5 |]
        | _ -> pick [| Null; Int 0; Int 1; Int -1; Int 7; Int 7; Int 42 |]
    | FloatType ->
        match edge with
        | 1 ->
            pick
                [| Null
                   Float 1.6e308
                   Float 1.7e308
                   Float -1.5e308
                   Float 1.0e308
                   Float 3.0 |]
        | 2 -> pick [| Null; Float nan; Float infinity; Float -infinity; Float 2.5; Int 2 |]
        | _ ->
            pick
                [| Null
                   Float 0.0
                   Float -0.0
                   Float 0.1
                   Float 0.2
                   Float 0.3
                   Float 1.0
                   Int 1
                   Float nan
                   Float -3.75
                   Float 1e-300 |]
    | DecimalType ->
        match edge with
        | 1 -> pick [| Null; Decimal("1" + System.String('0', 400)); Decimal "2.5"; Int 3 |]
        | 2 -> pick [| Null; Decimal "1.5"; Decimal "not a number"; Float 1.0 |]
        | _ ->
            pick
                [| Null
                   Decimal "1.50"
                   Decimal "1.5"
                   Decimal "-2"
                   Decimal "0.1"
                   Int 4
                   Decimal "0.10" |]
    | BoolType ->
        if edge = 2 then
            pick [| Null; Bool true; Int 1 |]
        else
            pick [| Null; Bool true; Bool false |]
    | DateType -> pick [| Null; Date "2026-01-02"; Date "2025-12-31"; Date "2026-01-02" |]
    | TimestampType _ -> pick [| Null; Timestamp "2026-01-02T03:04:05Z"; Timestamp "2026-01-02T03:04:04Z" |]
    | StringType ->
        if edge = 2 then
            pick [| Null; Str "b"; Int 3 |]
        else
            pick [| Null; Str "b"; Str "a"; Str ""; Str "B"; Str "a" |]
    // Phase 895: the range's ends (a sum past them overflows), cells outside the type (a float, a
    // string), and ordinary values with an int and a value past 2^53 among them.
    | Int64Type ->
        match edge with
        | 1 ->
            pick
                [| Null
                   Int64 System.Int64.MaxValue
                   Int64(System.Int64.MaxValue - 1L)
                   Int64 System.Int64.MinValue
                   Int64 1L |]
        | 2 -> pick [| Null; Int64 3L; Float 1.5; Str "x" |]
        | _ ->
            pick
                [| Null
                   Int64 0L
                   Int64 1L
                   Int64 -1L
                   Int64 9007199254740993L
                   Int 7
                   Int64 42L |]

let private lawTypes =
    [| IntType
       FloatType
       DecimalType
       StringType
       BoolType
       DateType
       TimestampType TimeUnit.Seconds
       Int64Type |]

/// Case `seed`: a column of 0 to 23 cells over 1 to 4 groups, some of which may receive no row.
let private drawCase (seed: int) : AggCase =
    let rng = System.Random(seed)
    let ty = lawTypes[rng.Next lawTypes.Length]

    let edge =
        if rng.Next 4 = 0 then 1
        elif rng.Next 6 = 0 then 2
        else 0

    let n = if rng.Next 8 = 0 then rng.Next 2 else rng.Next 24
    let groups = 1 + rng.Next 4

    // The cells as a column of the case's type HOLDS them (Core `1.0.0`, Phase 423): an int drawn
    // into a float or decimal column is the float or decimal of its value, and a cell no column of
    // the type holds is absent. The boxed carrier below is fed these, so it holds a column state.
    let held =
        KitColumn.create "" ty [ for _ in 1..n -> drawCell rng ty edge ]
        |> Column.toCells
        |> Array.ofList

    { Ty = ty
      Cells = held
      Groups = groups
      GroupOf = Array.init n (fun _ -> rng.Next groups) }

/// The case's members of group `g`, in row order — what `Column.aggregate` is handed.
let private membersOf (c: AggCase) (g: int) : Cell list =
    [ for i in 0 .. c.Cells.Length - 1 do
          if c.GroupOf[i] = g then
              yield c.Cells[i] ]

/// What one run of the law over `seeds` saw: the counterexamples, how many group-aggregates the
/// stream ANSWERED (as opposed to deferring), how many it deferred where `Column.aggregate` refused,
/// and how many it deferred where `Column.aggregate` answered.
type private LawRun =
    { Failures: string list
      Answered: int
      DeferredRefusals: int
      DeferredAnswers: int }

/// The differential law: every group-aggregate the stream answers is `Column.aggregate` over the
/// same members in the same order, to the bit; every case `Column.aggregate` refuses, the stream
/// defers. Each case is fed twice — over the typed carrier `Vec.pack` chooses, and over the boxed
/// carrier — so the typed loops and the cell-by-cell route are both held.
let private streamLaw (perturbation: DataFrame.GroupAgg.Perturbation) (seeds: int seq) : LawRun =
    let failures = ResizeArray<string>()
    let mutable answered = 0
    let mutable deferredRefusals = 0
    let mutable deferredAnswers = 0

    for seed in seeds do
        let c = drawCase seed
        let phys = Array.init c.Cells.Length id

        for v in [ Vec.pack c.Ty c.Cells; Cells(Array.copy c.Cells) ] do
            for fn in allAggFns do
                let s = DataFrame.GroupAgg.Stream(fn, c.Ty, v, c.Groups, perturbation)
                s.FeedAll(c.GroupOf, phys)

                for g in 0 .. c.Groups - 1 do
                    let expected = Column.aggregate fn (KitColumn.create "" c.Ty (membersOf c g))

                    match s.TryCell g, expected with
                    | ValueSome got, Ok want ->
                        answered <- answered + 1

                        // `Column.aggregate`'s answer with the evaluator's one NaN (Phase 404).
                        if not (sameCell got (canonicalNaNCell want)) then
                            failures.Add(
                                sprintf
                                    "seed %d %A over %A, group %d: streamed %A, Column.aggregate %A"
                                    seed
                                    fn
                                    c.Ty
                                    g
                                    got
                                    want
                            )
                    | ValueSome got, Error e ->
                        failures.Add(
                            sprintf
                                "seed %d %A over %A, group %d: streamed %A where Column.aggregate refused %A"
                                seed
                                fn
                                c.Ty
                                g
                                got
                                e
                        )
                    | ValueNone, Error _ -> deferredRefusals <- deferredRefusals + 1
                    | ValueNone, Ok _ -> deferredAnswers <- deferredAnswers + 1

    { Failures = List.ofSeq failures
      Answered = answered
      DeferredRefusals = deferredRefusals
      DeferredAnswers = deferredAnswers }

/// The GroupBy the evaluator computes, against the one the law's oracle computes: groups by token
/// in first-appearance order, then each aggregate as `Column.aggregate` over the group's members
/// (through `DataFrame.aggregateCells`, the evaluator's own envelope), the first error in group
/// order then aggregate order. Over the WHOLE step — the key probe, the streams, the deferrals and
/// the typed output columns — not just the accumulators.
let private groupByOracle (t: Table) (keys: string list) (aggs: Agg list) : Result<(string * Cell list) list, string> =
    let colCells name =
        Column.toCells (Table.tryColumn name t |> Option.get) |> List.toArray

    let tyOf name =
        t.Schema |> List.find (fun f -> f.Name = name) |> _.Type

    let keyCols = keys |> List.map colCells
    let n = Table.rowCount t
    let order = ResizeArray<string list>()
    let firstRow = System.Collections.Generic.Dictionary<string list, int>()
    let members = System.Collections.Generic.Dictionary<string list, ResizeArray<int>>()

    for i in 0 .. n - 1 do
        let k = keyCols |> List.map (fun cs -> Cell.token cs[i])

        if not (members.ContainsKey k) then
            order.Add k
            firstRow[k] <- i
            members[k] <- ResizeArray()

        members[k].Add i

    let results =
        [ for k in order ->
              aggs
              |> List.map (fun a ->
                  let src = colCells a.Of
                  DataFrame.aggregateCells a.Fn (tyOf a.Of) [ for i in members[k] -> src[i] ]) ]

    let firstError =
        results
        |> List.tryPick (
            List.tryPick (fun r ->
                match r with
                | Error e -> Some e
                | Ok _ -> None)
        )

    match firstError with
    | Some e -> Error(DataFrame.errorString e)
    | None ->
        Ok(
            [ for kn, cs in List.zip keys keyCols -> kn, [ for k in order -> cs[firstRow[k]] ] ]
            @ [ for j, a in List.indexed aggs ->
                    a.Name,
                    [ for r in results ->
                          match r[j] with
                          | Ok c -> c
                          | Error _ -> Null ] ]
        )

[<Tests>]
let streamedAggregateLaws =
    testList
        "DataFrame — streamed GroupBy aggregates equal Column.aggregate (Phase 323)"
        [ testCase "every streamed group-aggregate is Column.aggregate over the same members, to the bit"
          <| fun _ ->
              let run = streamLaw DataFrame.GroupAgg.Exact (seq { 0..2999 })

              if not (List.isEmpty run.Failures) then
                  failtestf
                      "the stream answers what Column.aggregate answers, or defers; %d counterexample(s), the first:\n%s"
                      (List.length run.Failures)
                      (run.Failures |> List.truncate 12 |> String.concat "\n")
              // Not vacuous: the stream answers most of what it is asked, and the pool reaches the
              // refusals and the recomputations it must defer (an int Sum past int32, a float Sum
              // past the range over finite input, a cell outside the column's type, Phase 306's
              // finite Mean of an overflowed sum).
              Expect.isGreaterThan run.Answered 50_000 "the stream answers, rather than deferring everything"
              Expect.isGreaterThan run.DeferredRefusals 500 "the pool reaches the refusals"
              Expect.isGreaterThan run.DeferredAnswers 1_000 "the pool reaches the deferred answers"

          testCase "the law is red against each perturbed accumulator"
          <| fun _ ->
              for p in
                  [ DataFrame.GroupAgg.MaxKeepsFirstTie
                    DataFrame.GroupAgg.NaNFirst
                    DataFrame.GroupAgg.SumIgnoresOverflow
                    DataFrame.GroupAgg.CountCountsNulls ] do
                  let run = streamLaw p (seq { 0..2999 })
                  Expect.isNonEmpty run.Failures (sprintf "the law finds the perturbation %A" p)

          testCase "a float Sum the stream answers is the left fold from 0.0, and an overflow over finite input defers"
          <| fun _ ->
              let xs = [| Float 0.1; Float 0.2; Float 0.3; Float -0.0 |]

              let s =
                  DataFrame.GroupAgg.Stream(Sum, FloatType, Vec.pack FloatType xs, 1, DataFrame.GroupAgg.Exact)

              s.FeedAll([| 0; 0; 0; 0 |], [| 0; 1; 2; 3 |])

              match s.TryCell 0 with
              | ValueSome(Float f) ->
                  Expect.equal
                      (System.BitConverter.DoubleToInt64Bits f)
                      (System.BitConverter.DoubleToInt64Bits(((0.0 + 0.1) + 0.2) + 0.3 + -0.0))
                      "the left fold, to the bit"
              | other -> failtestf "a float sum expected, got %A" other

              let big = [| Float 1.7e308; Float 1.7e308 |]

              let o =
                  DataFrame.GroupAgg.Stream(Sum, FloatType, Vec.pack FloatType big, 1, DataFrame.GroupAgg.Exact)

              o.FeedAll([| 0; 0 |], [| 0; 1 |])
              Expect.equal (o.TryCell 0) ValueNone "an overflow over finite input is Column.aggregate's to refuse"

              match
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [ "k" ],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "v"
                                Weight = None } ]
                        ) ]
                      (tbl
                          [ Field.create "k" StringType; Field.create "v" FloatType ]
                          [ column "k" StringType [ Str "a"; Str "a" ]
                            column "v" FloatType [ Float 1.7e308; Float 1.7e308 ] ])
              with
              | Error(OverflowError _) -> ()
              | other -> failtestf "the GroupBy refuses the overflowed sum by name, got %A" other

          testCase "the whole GroupBy step equals the oracle over drawn tables, keys and aggregates"
          <| fun _ ->
              let failures = ResizeArray<string>()
              let mutable errors = 0

              for seed in 0..1499 do
                  let c = drawCase seed
                  let rng = System.Random(seed + 7_000_000)
                  let n = c.Cells.Length
                  // Keys over three carriers — a string key and an int key (the unboxed probes) and a
                  // float key with a string (the cell-key probe), each with nulls.
                  let sk =
                      [ for i in 0 .. n - 1 ->
                            if rng.Next 7 = 0 then
                                Null
                            else
                                Str(string ("xyz"[c.GroupOf[i] % 3])) ]

                  let ik =
                      [ for i in 0 .. n - 1 -> if rng.Next 7 = 0 then Null else Int(c.GroupOf[i]) ]

                  let fk =
                      [ for i in 0 .. n - 1 ->
                            match rng.Next 5 with
                            | 0 -> Null
                            | 1 -> Float -0.0
                            | 2 -> Float 0.0
                            | 3 -> Float nan
                            | _ -> Float(float c.GroupOf[i]) ]

                  let t =
                      tbl
                          [ Field.create "sk" StringType
                            Field.create "ik" IntType
                            Field.create "fk" FloatType
                            Field.create "v" (c.Ty) ]
                          [ column "sk" StringType sk
                            column "ik" IntType ik
                            column "fk" FloatType fk
                            column "v" c.Ty (List.ofArray c.Cells) ]

                  let aggs =
                      allAggFns
                      |> List.filter (fun _ -> rng.Next 3 > 0)
                      |> List.mapi (fun j fn ->
                          { Name = sprintf "a%d" j
                            Fn = fn
                            Of = "v"
                            Weight = None })

                  for keys in [ [ "sk" ]; [ "ik" ]; [ "fk"; "sk" ] ] do
                      let expected = groupByOracle t keys aggs

                      let actual =
                          DataFrame.evalPipeline [ GroupBy(keys, aggs) ] t
                          |> Result.mapError DataFrame.errorString
                          |> Result.map (fun r -> r.Columns |> List.map (fun cl -> cl.Name, (Column.toCells cl)))

                      match expected, actual with
                      | Ok e, Ok a ->
                          let same =
                              List.length e = List.length a
                              && List.forall2
                                  (fun (n1, c1) (n2, c2) ->
                                      n1 = n2 && List.length c1 = List.length c2 && List.forall2 sameCell c1 c2)
                                  e
                                  a

                          if not same then
                              failures.Add(sprintf "seed %d keys %A: expected %A, got %A" seed keys e a)
                      | Error e, Error a ->
                          errors <- errors + 1

                          if e <> a then
                              failures.Add(sprintf "seed %d keys %A: expected error %s, got %s" seed keys e a)
                      | _ -> failures.Add(sprintf "seed %d keys %A: expected %A, got %A" seed keys expected actual)

              Expect.isEmpty
                  (List.ofSeq failures |> List.truncate 3)
                  (sprintf
                      "the GroupBy step is the oracle's, cell for cell: %s"
                      (String.concat " | " (Seq.truncate 3 failures)))

              Expect.isGreaterThan errors 100 "the drawn tables reach the refusals, and the first one is the oracle's" ]

/// The pivot as it aggregated before Phase 353, re-derived from the column layer: index groups by
/// token in first-appearance order, the on-values distinct and ordered by their canonical string,
/// and each (group, on-value) pair `Column.aggregate` over the group's rows whose on-cell matches
/// the on-value by `cellEq` (the numeric family as floats, every NaN one value, `Null` matching
/// nothing; a string ordinally), in frame order. The first refusal in group order, then column
/// order, is the answer.
let private pivotOracle (t: Table) (index: string list) (on: string) (values: string) (fn: AggFn) =
    let colCells name =
        Column.toCells (Table.tryColumn name t |> Option.get) |> List.toArray

    let ty = t.Schema |> List.find (fun f -> f.Name = values) |> _.Type
    let idxCols = index |> List.map colCells
    let onCells = colCells on
    let valCells = colCells values
    let n = Table.rowCount t

    let cellEq (a: Cell) (b: Cell) : bool =
        let num c =
            match c with
            | Int i -> Some(float i)
            | Float f -> Some f
            | _ -> None

        match a, b with
        | Null, _
        | _, Null -> false
        | _ ->
            match num a, num b with
            | Some x, Some y -> (System.Double.IsNaN x && System.Double.IsNaN y) || x = y
            | _ -> a = b

    // Phase 468 (D35): on-values of one text that `cellEq` equates are one column.
    let onValues =
        onCells
        |> Array.filter (fun c -> not (Cell.isNull c))
        |> List.ofArray
        |> List.distinct
        |> List.sortBy DataFrame.cellString
        |> List.fold
            (fun kept ov ->
                if
                    kept
                    |> List.exists (fun k -> DataFrame.cellString k = DataFrame.cellString ov && cellEq k ov)
                then
                    kept
                else
                    kept @ [ ov ])
            []

    let order = ResizeArray<string list>()
    let firstRow = System.Collections.Generic.Dictionary<string list, int>()
    let members = System.Collections.Generic.Dictionary<string list, ResizeArray<int>>()

    for i in 0 .. n - 1 do
        let k = idxCols |> List.map (fun cs -> Cell.token cs[i])

        if not (members.ContainsKey k) then
            order.Add k
            firstRow[k] <- i
            members[k] <- ResizeArray()

        members[k].Add i

    let pairCells (k: string list) (ov: Cell) : Cell list =
        [ for i in members[k] do
              if cellEq onCells[i] ov then
                  yield valCells[i] ]

    let results =
        [ for k in order -> onValues |> List.map (fun ov -> DataFrame.aggregateCells fn ty (pairCells k ov)) ]

    let firstError =
        results
        |> List.tryPick (
            List.tryPick (fun r ->
                match r with
                | Error e -> Some e
                | Ok _ -> None)
        )

    match firstError with
    | Some e -> Error(DataFrame.errorString e)
    | None ->
        Ok(
            [ for kn, cs in List.zip index idxCols -> kn, [ for k in order -> cs[firstRow[k]] ] ]
            @ [ for j, ov in List.indexed onValues ->
                    DataFrame.cellString ov,
                    [ for r in results ->
                          match r[j] with
                          | Ok c -> c
                          | Error _ -> Null ] ]
        )

[<Tests>]
let pivotStreamLaws =
    testList
        "DataFrame — the pivot's streamed pairs equal Column.aggregate per pair (Phase 353)"
        [ testCase "the whole Pivot step equals the per-pair oracle over drawn tables, on-values and aggregates"
          <| fun _ ->
              let failures = ResizeArray<string>()
              let mutable errors = 0
              let mutable answers = 0
              let mutable presentCells = 0

              for seed in 0..2999 do
                  let c = drawCase seed
                  let rng = System.Random(seed + 9_000_000)
                  let n = c.Cells.Length

                  let g =
                      [ for i in 0 .. n - 1 ->
                            if rng.Next 9 = 0 then
                                Null
                            else
                                Str(string ("xyzw"[c.GroupOf[i]])) ]

                  let h = [ for _ in 0 .. n - 1 -> if rng.Next 6 = 0 then Null else Int(rng.Next 2) ]

                  // The on column over two carriers: numbers whose `cellEq` merges what the token
                  // keeps apart (`Int 1` and `Float 1.0`, `-0` and `0`, every NaN), and strings.
                  let numericOn = rng.Next 2 = 0

                  let o =
                      [ for _ in 0 .. n - 1 ->
                            if numericOn then
                                match rng.Next 8 with
                                | 0 -> Null
                                | 1 -> Int 1
                                | 2 -> Float 1.0
                                | 3 -> Float nan
                                | 4 -> Float -0.0
                                | 5 -> Float 0.0
                                | 6 -> Float 2.5
                                | _ -> Int 7
                            else
                                match rng.Next 5 with
                                | 0 -> Null
                                | 1 -> Str "p"
                                | 2 -> Str "q"
                                | 3 -> Str ""
                                | _ -> Str "P" ]

                  let oTy = if numericOn then FloatType else StringType

                  let t =
                      tbl
                          [ Field.create "g" StringType
                            Field.create "h" IntType
                            Field.create "o" (oTy)
                            Field.create "v" (c.Ty) ]
                          [ column "g" StringType g
                            column "h" IntType h
                            column "o" oTy o
                            column "v" c.Ty (List.ofArray c.Cells) ]

                  let fn = allAggFns[rng.Next(List.length allAggFns)]

                  for index in [ [ "g" ]; [ "g"; "h" ] ] do
                      let expected = pivotOracle t index "o" "v" fn

                      let actual =
                          DataFrame.evalPipeline
                              [ Pivot
                                    { Index = index
                                      On = "o"
                                      Values = "v"
                                      Agg = fn } ]
                              t
                          |> Result.mapError DataFrame.errorString
                          |> Result.map (fun r -> r.Columns |> List.map (fun cl -> cl.Name, (Column.toCells cl)))

                      match expected, actual with
                      | Ok e, Ok a ->
                          answers <- answers + 1

                          for _, cs in e do
                              for cell in cs do
                                  if not (Cell.isNull cell) then
                                      presentCells <- presentCells + 1

                          let same =
                              List.length e = List.length a
                              && List.forall2
                                  (fun (n1, c1) (n2, c2) ->
                                      n1 = n2 && List.length c1 = List.length c2 && List.forall2 sameCell c1 c2)
                                  e
                                  a

                          if not same then
                              failures.Add(sprintf "seed %d %A %A: expected %A, got %A" seed fn index e a)
                      | Error e, Error a ->
                          errors <- errors + 1

                          if e <> a then
                              failures.Add(sprintf "seed %d %A %A: expected error %s, got %s" seed fn index e a)
                      | _ -> failures.Add(sprintf "seed %d %A %A: expected %A, got %A" seed fn index expected actual)

              Expect.isEmpty
                  (List.ofSeq failures |> List.truncate 3)
                  (sprintf
                      "the Pivot step is the per-pair oracle's, cell for cell: %s"
                      (String.concat " | " (Seq.truncate 3 failures)))

              // Not vacuous: the drawn tables reach the refusals and answer many present cells.
              Expect.isGreaterThan errors 100 "the drawn tables reach the refusals, and the first one is the oracle's"
              Expect.isGreaterThan answers 3_000 "most drawn pivots answer"
              Expect.isGreaterThan presentCells 10_000 "the answers hold present cells, not only nulls"

          testCase "the oracle has teeth: it tells a pivot that drops cellEq's merge from the real one"
          <| fun _ ->
              // Two NaN on-values are one pivot column (Phase 468, D35: one text, cellEq-equal) that
              // collects BOTH rows under cellEq (NaN matches NaN); a pivot that matched by `=` would
              // give it no row. The
              // lever was `Int 1` beside `Float 1.0` until Core `1.0.0` made the float column hold
              // the int as `1.0` (Phase 423) — one on-value, which no matching could split.
              let t =
                  tbl
                      [ Field.create "g" StringType
                        Field.create "o" FloatType
                        Field.create "v" IntType ]
                      [ column "g" StringType [ Str "a"; Str "a" ]
                        column "o" FloatType [ Float nan; Float nan ]
                        column "v" IntType [ Int 10; Int 20 ] ]

              match pivotOracle t [ "g" ] "o" "v" Sum with
              | Ok cols ->
                  Expect.equal
                      (cols |> List.map snd)
                      [ [ Str "a" ]; [ Int 30 ] ]
                      "the one NaN column collects every cellEq match"
              | Error e -> failtestf "the oracle refused: %s" e ]

[<Tests>]
let nowTests =
    testList
        "DataFrame.Now"
        [ testCase "nowLaws certify the pinned clock: determinism, one reading per grain, strict refusal (Phase 125)"
          <| fun _ ->
              let results = Conformance.nowLaws 1250 150
              Expect.equal (List.length results) 5 "five now laws reported"

              if results |> List.exists (fun r -> not r.Passed) then
                  let fails =
                      results
                      |> List.filter (fun r -> not r.Passed)
                      |> List.map (fun r -> sprintf "%s — %A" r.Law r.Counterexample)

                  failtestf "nowLaws failed:\n%s" (String.concat "\n" fails)

              Expect.equal (Conformance.nowLaws 1250 150) results "same seed ⇒ identical report"

          testCase "Now round-trips through the canonical wire on both grains"
          <| fun _ ->
              for grain, tag in [ NowGrain.Date, "date"; NowGrain.Timestamp, "timestamp" ] do
                  let pipeline = [ Derive("t", Now grain) ]
                  let json = DataFrameCodec.encodePipeline pipeline

                  Expect.stringContains json ("{\"$type\":\"now\",\"grain\":\"" + tag + "\"}") "the canonical now form"

                  match DataFrameCodec.decodePipeline json with
                  | Ok back -> Expect.equal back pipeline "decode ∘ encode is the identity on a Now"
                  | Error e -> failtestf "decode failed for grain %s: %A" tag e

          testCase "an unknown grain is refused and ENUMERATES the alternatives (GP5)"
          <| fun _ ->
              match
                  DataFrameCodec.decodePipeline
                      """[{"$type":"derive","name":"t","expr":{"$type":"now","grain":"fortnight"}}]"""
              with
              | Error(UnknownTag("fortnight", alts)) -> Expect.equal alts [ "date"; "timestamp" ] "both grains named"
              | other -> failtestf "expected an enumerating UnknownType, got %A" other

          testCase "usesNow reads clock dependence off the pipeline, and a param-only one is not clock-dependent"
          <| fun _ ->
              Expect.isTrue
                  (Transform.usesNow [ Filter(col "d" .> (Now NowGrain.Date)) ])
                  "a Now nested inside an expression is found"

              Expect.isFalse
                  (Transform.usesNow [ Filter(col "d" .> param "asOf") ])
                  "the hand-threaded param idiom is NOT clock-dependent — that is the point of the ask"

          testCase "substituteNow leaves no Now behind, so what evaluates is literals"
          <| fun _ ->
              let clock: ClockWitness =
                  fun g ->
                      match g with
                      | NowGrain.Date -> Date "2026-09-13"
                      | NowGrain.Timestamp -> Timestamp "2026-09-13T00:00:00Z"

              let pinned =
                  Transform.substituteNow clock [ Derive("a", Now NowGrain.Date); Derive("b", Now NowGrain.Timestamp) ]

              Expect.isFalse (Transform.usesNow pinned) "no Now survives the substitution"

              Expect.equal
                  pinned
                  [ Derive("a", litDate "2026-09-13")
                    Derive("b", litTimestamp "2026-09-13T00:00:00Z") ]
                  "each Now became the witness's own literal, at its own grain" ]

[<Tests>]
let slotTests =
    testList
        "DataFrame.Slot"
        [ testCase "slotParamLaws certify a slot param resolves exactly as an expression param (Phase 125)"
          <| fun _ ->
              let results = Conformance.slotParamLaws 12500 120
              Expect.equal (List.length results) 6 "six slot laws reported"

              if results |> List.exists (fun r -> not r.Passed) then
                  let fails =
                      results
                      |> List.filter (fun r -> not r.Passed)
                      |> List.map (fun r -> sprintf "%s — %A" r.Law r.Counterexample)

                  failtestf "slotParamLaws failed:\n%s" (String.concat "\n" fails)

              Expect.equal (Conformance.slotParamLaws 12500 120) results "same seed ⇒ identical report"

          // The adoption claim, checked rather than asserted: the 0.23.0 slot widening costs a
          // consumer that binds nothing NOTHING on the wire — a literal slot still encodes as the
          // bare value, never as an object. `0.28.0` then renamed the key's MEMBER (`col` →
          // `column`, D48), which moves these bytes for a reason that is not the widening; the
          // property the widening promised is the SHAPE of the value, and it is unchanged.
          testCase "a literal-only Sort/Limit slot still encodes as the bare value"
          <| fun _ ->
              Expect.equal
                  (DataFrameCodec.encodePipeline [ Transform.sortBy [ "total", Desc ]; Transform.limit 10 5 ])
                  "[{\"$type\":\"sort\",\"by\":[{\"column\":\"total\",\"dir\":\"desc\"}]},{\"$type\":\"limit\",\"n\":10,\"offset\":5}]"
                  "a literal slot is the bare value it always was"

          testCase "a param slot round-trips through the canonical wire"
          <| fun _ ->
              let pipeline =
                  [ Sort [ Slot.Param "orderBy", Asc ]; Limit(Slot.Param "take", Slot.Lit 0) ]

              let json = DataFrameCodec.encodePipeline pipeline
              Expect.stringContains json "{\"$param\":\"orderBy\"}" "the param slot's own wire shape"
              Expect.stringContains json "\"n\":{\"$param\":\"take\"}" "a param at a count slot"
              Expect.stringContains json "\"offset\":0" "the literal half stays bare"

              match DataFrameCodec.decodePipeline json with
              | Ok back -> Expect.equal back pipeline "decode ∘ encode is the identity over slots"
              | Error e -> failtestf "decode failed: %A" e

          testCase "a malformed param slot is refused, not read as a literal"
          <| fun _ ->
              match DataFrameCodec.decodePipeline """[{"$type":"limit","n":{"$param":7}}]""" with
              | Error(MalformedShape m) -> Expect.stringContains m "$param" "the refusal names the member"
              | other -> failtestf "expected a MalformedShape, got %A" other

              match DataFrameCodec.decodePipeline """[{"$type":"limit","n":{"count":7}}]""" with
              | Error(MalformedShape m) -> Expect.stringContains m "limit n" "the refusal names the slot"
              | other -> failtestf "expected a MalformedShape, got %A" other

          // The static walk's honesty, which is the one place the widening could have introduced a
          // WRONG answer rather than a refused one: `readColumns` cannot see a param sort column, so
          // `evalFrom` must not reuse a prior result on the strength of it.
          testCase "evalFrom declines the reuse while a slot param stands"
          <| fun _ ->
              let table =
                  { Schema = [ Field.create "a" IntType; Field.create "z" IntType ]
                    Columns =
                      [ KitColumn.create "a" IntType [ Int 2; Int 1 ]
                        KitColumn.create "z" IntType [ Int 9; Int 8 ] ] }

              let pipeline = [ Sort [ Slot.Param "orderBy", Asc ] ]

              // `z` is not a column any LITERAL key names, so the pre-0.23.0 reasoning would have
              // reused the prior table. The param could BE "z", so the reuse is not available.
              match DataFrame.evalFrom table (ColumnValuesChanged "z") pipeline table with
              | Error(UnboundParam("orderBy", _)) -> ()
              | other -> failtestf "expected the declined reuse to reach the evaluator and refuse, got %A" other

          testCase "Incremental.plan declines a slot-param sort BY NAME rather than guessing"
          <| fun _ ->
              match (Incremental.plan [ Sort [ Slot.Param "orderBy", Asc ] ]).Strategy with
              | ReferenceOnly(UnresolvedSlotParam("sort", "orderBy")) -> ()
              | other -> failtestf "expected a named UnresolvedSlotParam fall-back, got %A" other

              match (Incremental.plan [ Transform.sortBy [ "a", Asc ] ]).Strategy with
              | ReferenceOnly r -> failtestf "a literal sort must still be planned, got a fall-back: %A" r
              | _ -> () ]

// ---- Phase 264: the join, pivot and window answers the pre-phase evaluator gave ----
//
// Every expected table below was captured by RUNNING the nested-loop join, the per-pair pivot scan
// and the list-skipping rolling window at the commit before Phase 264 replaced them, over fixtures
// built to discriminate: duplicate keys on both sides, a null key on each side, an `Int` key that
// `cellEq` matches to a `Float` one (and `0` to `-0.0`), `NaN` keys (which `cellEq` matches to each
// other), right rows no left row matches, a pivot with a null on-value, a repeated index key and two
// numerically-equal on-values, and rolling windows whose leading run is null and whose sums are
// order-sensitive in the last bit. Equality with THOSE answers is the acceptance, not a reading of
// the semantics.

/// A cell rendered exactly: a float by its round-trip text, so `-0.0`, `NaN` and the last bit of a
/// sum are visible to the comparison (structural equality on `Float nan` is false, and `%A` rounds).
let private exactCell (c: Cell) : string =
    match c with
    | Float f -> "f:" + f.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
    | other -> sprintf "%A" other

let private expectOracle (label: string) (expected: (string * Cell list) list) (actual: Table) =
    Expect.equal
        (actual.Columns
         |> List.map (fun c -> c.Name, (Column.toCells c) |> List.map exactCell))
        (expected |> List.map (fun (n, cs) -> n, cs |> List.map exactCell))
        label

let private strs xs = xs |> List.map Str

let private joinLeft =
    tbl
        [ Field.create "k" IntType; Field.create "lv" StringType ]
        [ column "k" IntType [ Int 1; Int 2; Null; Int 1; Int 4; Int 0 ]
          column "lv" StringType (strs [ "a"; "b"; "c"; "d"; "e"; "f" ]) ]

let private joinRight =
    tbl
        [ Field.create "k" FloatType; Field.create "rv" StringType ]
        [ column "k" FloatType [ Float 1.0; Float 3.0; Null; Float 1.0; Float 2.0; Float -0.0 ]
          column "rv" StringType (strs [ "x"; "y"; "z"; "w"; "v"; "u" ]) ]

let private join2Left =
    tbl
        [ Field.create "s" StringType
          Field.create "f" FloatType
          Field.create "lv" StringType ]
        [ column "s" StringType [ Str "p"; Str "p"; Str "q"; Null; Str "p" ]
          column "f" FloatType [ Float nan; Float 1.5; Float nan; Float 1.5; Float infinity ]
          column "lv" StringType (strs [ "a"; "b"; "c"; "d"; "e" ]) ]

let private join2Right =
    tbl
        [ Field.create "s" StringType
          Field.create "f" FloatType
          Field.create "rv" StringType ]
        [ column "s" StringType [ Str "p"; Str "q"; Str "p"; Str "p"; Str "p" ]
          column "f" FloatType [ Float nan; Float nan; Float 1.5; Float 2.0; Float infinity ]
          column "rv" StringType (strs [ "x"; "y"; "z"; "w"; "v" ]) ]

let private pivotSrc =
    tbl
        [ Field.create "g" StringType
          Field.create "h" IntType
          Field.create "o" StringType
          Field.create "v" FloatType ]
        [ column "g" StringType [ Str "a"; Str "b"; Str "a"; Str "a"; Str "b"; Null; Str "a"; Str "b" ]
          column "h" IntType [ Int 1; Int 1; Int 1; Int 2; Int 1; Int 1; Int 1; Int 1 ]
          column "o" StringType [ Str "x"; Str "y"; Str "x"; Null; Str "x"; Str "y"; Str "z"; Str "y" ]
          column
              "v"
              FloatType
              [ Float 0.1
                Float 2.0
                Float 0.2
                Float 4.0
                Float 5.0
                Float 6.0
                Float 0.3
                Null ] ]

let private pivotNumericOn =
    tbl
        [ Field.create "g" StringType
          Field.create "o" FloatType
          Field.create "v" IntType ]
        [ column "g" StringType [ Str "a"; Str "a"; Str "b"; Str "a"; Str "b"; Str "a" ]
          column "o" FloatType [ Int 1; Float 1.0; Int 2; Float nan; Float nan; Null ]
          column "v" IntType [ Int 10; Int 20; Int 30; Int 40; Int 50; Int 60 ] ]

let private windowSrc =
    tbl
        [ Field.create "p" StringType
          Field.create "ord" IntType
          Field.create "v" FloatType ]
        [ column "p" StringType (strs [ "A"; "B"; "A"; "A"; "B"; "A"; "B"; "A"; "A"; "A" ])
          column "ord" IntType ([ 5; 1; 3; 1; 2; 2; 3; 4; 6; 7 ] |> List.map Int)
          column
              "v"
              FloatType
              [ Float 1e16
                Null
                Float 0.1
                Null
                Int 3
                Null
                Float 0.7
                Float 0.2
                Float -1e16
                Float 1.0 ] ]

/// The pre-phase answer for `join1 Inner`.
let private oJoin1Inner: (string * Cell list) list =
    [ "k", [ Int 1; Int 1; Int 2; Int 1; Int 1; Int 0 ]
      "lv", [ Str "a"; Str "a"; Str "b"; Str "d"; Str "d"; Str "f" ]
      "k_right", [ Float 1.0; Float 1.0; Float 2.0; Float 1.0; Float 1.0; Float -0.0 ]
      "rv", [ Str "x"; Str "w"; Str "v"; Str "x"; Str "w"; Str "u" ] ]

/// The pre-phase answer for `join1 Left`.
let private oJoin1Left: (string * Cell list) list =
    [ "k", [ Int 1; Int 1; Int 2; Null; Int 1; Int 1; Int 4; Int 0 ]
      "lv", [ Str "a"; Str "a"; Str "b"; Str "c"; Str "d"; Str "d"; Str "e"; Str "f" ]
      "k_right",
      [ Float 1.0
        Float 1.0
        Float 2.0
        Null
        Float 1.0
        Float 1.0
        Null
        Float -0.0 ]
      "rv", [ Str "x"; Str "w"; Str "v"; Null; Str "x"; Str "w"; Null; Str "u" ] ]

/// The pre-phase answer for `join1 Right`.
let private oJoin1Right: (string * Cell list) list =
    [ "k", [ Int 1; Int 1; Int 2; Int 1; Int 1; Int 0; Null; Null ]
      "lv", [ Str "a"; Str "a"; Str "b"; Str "d"; Str "d"; Str "f"; Null; Null ]
      "k_right",
      [ Float 1.0
        Float 1.0
        Float 2.0
        Float 1.0
        Float 1.0
        Float -0.0
        Float 3.0
        Null ]
      "rv", [ Str "x"; Str "w"; Str "v"; Str "x"; Str "w"; Str "u"; Str "y"; Str "z" ] ]

/// The pre-phase answer for `join1 Outer`.
let private oJoin1Outer: (string * Cell list) list =
    [ "k", [ Int 1; Int 1; Int 2; Null; Int 1; Int 1; Int 4; Int 0; Null; Null ]
      "lv",
      [ Str "a"
        Str "a"
        Str "b"
        Str "c"
        Str "d"
        Str "d"
        Str "e"
        Str "f"
        Null
        Null ]
      "k_right",
      [ Float 1.0
        Float 1.0
        Float 2.0
        Null
        Float 1.0
        Float 1.0
        Null
        Float -0.0
        Float 3.0
        Null ]
      "rv",
      [ Str "x"
        Str "w"
        Str "v"
        Null
        Str "x"
        Str "w"
        Null
        Str "u"
        Str "y"
        Str "z" ] ]

/// The pre-phase answer for `join1 Semi`.
let private oJoin1Semi: (string * Cell list) list =
    [ "k", [ Int 1; Int 2; Int 1; Int 0 ]
      "lv", [ Str "a"; Str "b"; Str "d"; Str "f" ] ]

/// The pre-phase answer for `join1 Anti`.
let private oJoin1Anti: (string * Cell list) list =
    [ "k", [ Null; Int 4 ]; "lv", [ Str "c"; Str "e" ] ]

/// The pre-phase answer for `join2 Inner`.
let private oJoin2Inner: (string * Cell list) list =
    [ "s", [ Str "p"; Str "p"; Str "q"; Str "p" ]
      "f", [ Float nan; Float 1.5; Float nan; Float infinity ]
      "lv", [ Str "a"; Str "b"; Str "c"; Str "e" ]
      "s_right", [ Str "p"; Str "p"; Str "q"; Str "p" ]
      "f_right", [ Float nan; Float 1.5; Float nan; Float infinity ]
      "rv", [ Str "x"; Str "z"; Str "y"; Str "v" ] ]

/// The pre-phase answer for `join2 Left`.
let private oJoin2Left: (string * Cell list) list =
    [ "s", [ Str "p"; Str "p"; Str "q"; Null; Str "p" ]
      "f", [ Float nan; Float 1.5; Float nan; Float 1.5; Float infinity ]
      "lv", [ Str "a"; Str "b"; Str "c"; Str "d"; Str "e" ]
      "s_right", [ Str "p"; Str "p"; Str "q"; Null; Str "p" ]
      "f_right", [ Float nan; Float 1.5; Float nan; Null; Float infinity ]
      "rv", [ Str "x"; Str "z"; Str "y"; Null; Str "v" ] ]

/// The pre-phase answer for `join2 Right`.
let private oJoin2Right: (string * Cell list) list =
    [ "s", [ Str "p"; Str "p"; Str "q"; Str "p"; Null ]
      "f", [ Float nan; Float 1.5; Float nan; Float infinity; Null ]
      "lv", [ Str "a"; Str "b"; Str "c"; Str "e"; Null ]
      "s_right", [ Str "p"; Str "p"; Str "q"; Str "p"; Str "p" ]
      "f_right", [ Float nan; Float 1.5; Float nan; Float infinity; Float 2.0 ]
      "rv", [ Str "x"; Str "z"; Str "y"; Str "v"; Str "w" ] ]

/// The pre-phase answer for `join2 Outer`.
let private oJoin2Outer: (string * Cell list) list =
    [ "s", [ Str "p"; Str "p"; Str "q"; Null; Str "p"; Null ]
      "f", [ Float nan; Float 1.5; Float nan; Float 1.5; Float infinity; Null ]
      "lv", [ Str "a"; Str "b"; Str "c"; Str "d"; Str "e"; Null ]
      "s_right", [ Str "p"; Str "p"; Str "q"; Null; Str "p"; Str "p" ]
      "f_right", [ Float nan; Float 1.5; Float nan; Null; Float infinity; Float 2.0 ]
      "rv", [ Str "x"; Str "z"; Str "y"; Null; Str "v"; Str "w" ] ]

/// The pre-phase answer for `join2 Semi`.
let private oJoin2Semi: (string * Cell list) list =
    [ "s", [ Str "p"; Str "p"; Str "q"; Str "p" ]
      "f", [ Float nan; Float 1.5; Float nan; Float infinity ]
      "lv", [ Str "a"; Str "b"; Str "c"; Str "e" ] ]

/// The pre-phase answer for `join2 Anti`.
let private oJoin2Anti: (string * Cell list) list =
    [ "s", [ Null ]; "f", [ Float 1.5 ]; "lv", [ Str "d" ] ]

/// The pre-phase answer for `pivot2 Sum`.
let private oPivot2Sum: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Float 0.30000000000000004; Float 5.0; Null; Null ]
      "y", [ Null; Float 2.0; Null; Float 6.0 ]
      "z", [ Float 0.3; Null; Null; Null ] ]

/// The pre-phase answer for `pivot2 Mean`.
let private oPivot2Mean: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Float 0.15000000000000002; Float 5.0; Null; Null ]
      "y", [ Null; Float 2.0; Null; Float 6.0 ]
      "z", [ Float 0.3; Null; Null; Null ] ]

/// The pre-phase answer for `pivot2 First`.
let private oPivot2First: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Float 0.1; Float 5.0; Null; Null ]
      "y", [ Null; Float 2.0; Null; Float 6.0 ]
      "z", [ Float 0.3; Null; Null; Null ] ]

/// The pre-phase answer for `pivot2 Last`.
let private oPivot2Last: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Float 0.2; Float 5.0; Null; Null ]
      "y", [ Null; Null; Null; Float 6.0 ]
      "z", [ Float 0.3; Null; Null; Null ] ]

/// The pre-phase answer for `pivot2 Count`.
let private oPivot2Count: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Int 2; Int 1; Int 0; Int 0 ]
      "y", [ Int 0; Int 1; Int 0; Int 1 ]
      "z", [ Int 1; Int 0; Int 0; Int 0 ] ]

/// The pre-phase answer for `pivot2 Min`.
let private oPivot2Min: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Str "a"; Null ]
      "h", [ Int 1; Int 1; Int 2; Int 1 ]
      "x", [ Float 0.1; Float 5.0; Null; Null ]
      "y", [ Null; Float 2.0; Null; Float 6.0 ]
      "z", [ Float 0.3; Null; Null; Null ] ]

/// The pre-phase answer for `pivot1 Sum`.
let private oPivot1Sum: (string * Cell list) list =
    [ "g", [ Str "a"; Str "b"; Null ]
      "x", [ Float 0.30000000000000004; Float 5.0; Null ]
      "y", [ Null; Float 2.0; Float 6.0 ]
      "z", [ Float 0.3; Null; Null ] ]

/// The pre-phase answer for `pivotNum Sum`.
let private oPivotnumSum: (string * Cell list) list =
    // The pre-phase answer held TWO `1` columns: `Int 1` and `Float 1.0` were two on-values, each
    // collecting both rows under cellEq. Since Core `1.0.0` (Phase 423) the float column holds the
    // int as `1.0`, so there is one on-value `1` and one column. The two NaN on-values were two
    // identical columns of one name, each collecting both NaN rows under cellEq, until Phase 468
    // (D35) made them the one column they name.
    [ "g", [ Str "a"; Str "b" ]
      "\"NaN\"", [ Int 40; Int 50 ]
      "1", [ Int 30; Null ]
      "2", [ Null; Int 30 ] ]

/// The pre-phase answer for `window RollingSum`.
let private oWindowRollingsum: (string * Cell list) list =
    [ "p",
      [ Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "B"
        Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "A" ]
      "ord", [ Int 5; Int 1; Int 3; Int 1; Int 2; Int 2; Int 3; Int 4; Int 6; Int 7 ]
      "v",
      [ Float 10000000000000000.0
        Null
        Float 0.1
        Null
        Float 3.0 // the source's `Int 3`, as the float column holds it (Core `1.0.0`, Phase 423)
        Null
        Float 0.7
        Float 0.2
        Float -10000000000000000.0
        Float 1.0 ]
      "w",
      [ Float 10000000000000000.0
        Null
        Float 0.1
        Null
        Float 3.0
        Null
        Float 3.7
        Float 0.30000000000000004
        Float 0.0
        Float 1.0 ] ]

/// The pre-phase answer for `window RollingMean`.
let private oWindowRollingmean: (string * Cell list) list =
    [ "p",
      [ Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "B"
        Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "A" ]
      "ord", [ Int 5; Int 1; Int 3; Int 1; Int 2; Int 2; Int 3; Int 4; Int 6; Int 7 ]
      "v",
      [ Float 10000000000000000.0
        Null
        Float 0.1
        Null
        Float 3.0 // the source's `Int 3`, as the float column holds it (Core `1.0.0`, Phase 423)
        Null
        Float 0.7
        Float 0.2
        Float -10000000000000000.0
        Float 1.0 ]
      "w",
      [ Float 3333333333333333.5
        Null
        Float 0.1
        Null
        Float 3.0
        Null
        Float 1.85
        Float 0.15000000000000002
        Float 0.0
        Float 0.3333333333333333 ] ]

/// The pre-phase answer for `window RowNumber`.
let private oWindowRownumber: (string * Cell list) list =
    [ "p",
      [ Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "B"
        Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "A" ]
      "ord", [ Int 5; Int 1; Int 3; Int 1; Int 2; Int 2; Int 3; Int 4; Int 6; Int 7 ]
      "v",
      [ Float 10000000000000000.0
        Null
        Float 0.1
        Null
        Float 3.0 // the source's `Int 3`, as the float column holds it (Core `1.0.0`, Phase 423)
        Null
        Float 0.7
        Float 0.2
        Float -10000000000000000.0
        Float 1.0 ]
      "w", [ Int 5; Int 1; Int 3; Int 1; Int 2; Int 2; Int 3; Int 4; Int 6; Int 7 ] ]

/// The pre-phase answer for `window CumulSum`.
let private oWindowCumulsum: (string * Cell list) list =
    [ "p",
      [ Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "B"
        Str "A"
        Str "B"
        Str "A"
        Str "A"
        Str "A" ]
      "ord", [ Int 5; Int 1; Int 3; Int 1; Int 2; Int 2; Int 3; Int 4; Int 6; Int 7 ]
      "v",
      [ Float 10000000000000000.0
        Null
        Float 0.1
        Null
        Float 3.0 // the source's `Int 3`, as the float column holds it (Core `1.0.0`, Phase 423)
        Null
        Float 0.7
        Float 0.2
        Float -10000000000000000.0
        Float 1.0 ]
      "w",
      [ Float 10000000000000000.0
        Float 0.0
        Float 0.1
        Float 0.0
        Float 3.0
        Float 0.0
        Float 3.7
        Float 0.30000000000000004
        Float 0.0
        Float 1.0 ] ]

[<Tests>]
let phase264OracleTests =
    testList
        "DataFrame.Phase264Oracle"
        [ testCase "Phase 264 — the hash join reproduces the nested loop: duplicates, nulls, Int/Float and -0.0 keys"
          <| fun _ ->
              let join how =
                  DataFrame.evalPipeline [ Join(Embedded joinRight, [ "k", "k" ], how) ] joinLeft
                  |> okTable

              expectOracle "inner" oJoin1Inner (join Inner)
              expectOracle "left" oJoin1Left (join Left)

              expectOracle
                  "right: unmatched right rows after every left-side row, in right order"
                  oJoin1Right
                  (join Right)

              expectOracle "outer" oJoin1Outer (join Outer)
              expectOracle "semi" oJoin1Semi (join Semi)
              expectOracle "anti" oJoin1Anti (join Anti)

          testCase "Phase 264 — the hash join reproduces the nested loop on a two-column key with NaN and a null"
          <| fun _ ->
              let join how =
                  DataFrame.evalPipeline [ Join(Embedded join2Right, [ "s", "s"; "f", "f" ], how) ] join2Left
                  |> okTable

              expectOracle "inner" oJoin2Inner (join Inner)
              expectOracle "left" oJoin2Left (join Left)
              expectOracle "right" oJoin2Right (join Right)
              expectOracle "outer" oJoin2Outer (join Outer)
              expectOracle "semi" oJoin2Semi (join Semi)
              expectOracle "anti" oJoin2Anti (join Anti)

          testCase "Phase 264 — the one-pass pivot reproduces the per-pair scan: null on-value, repeated index key"
          <| fun _ ->
              let pivot index agg =
                  DataFrame.evalPipeline
                      [ Pivot
                            { Index = index
                              On = "o"
                              Values = "v"
                              Agg = agg } ]
                      pivotSrc
                  |> okTable

              expectOracle "sum, cells aggregated in frame order" oPivot2Sum (pivot [ "g"; "h" ] Sum)
              expectOracle "mean" oPivot2Mean (pivot [ "g"; "h" ] Mean)
              expectOracle "first" oPivot2First (pivot [ "g"; "h" ] First)
              expectOracle "last" oPivot2Last (pivot [ "g"; "h" ] Last)
              expectOracle "count: an absent pair aggregates the empty list" oPivot2Count (pivot [ "g"; "h" ] Count)
              expectOracle "min" oPivot2Min (pivot [ "g"; "h" ] Min)
              expectOracle "one index column" oPivot1Sum (pivot [ "g" ] Sum)

          testCase
              "Phase 264 — the one-pass pivot keeps the cellEq matching: Int 1 and Float 1.0, NaN and NaN in one column"
          <| fun _ ->
              DataFrame.evalPipeline
                  [ Pivot
                        { Index = [ "g" ]
                          On = "o"
                          Values = "v"
                          Agg = Sum } ]
                  pivotNumericOn
              |> okTable
              |> expectOracle "numerically-equal on-values each collect every cellEq match" oPivotnumSum

          testCase "Phase 264 — rolling windows and the scatter restore reproduce the pre-phase bits"
          <| fun _ ->
              let window fn =
                  DataFrame.evalPipeline
                      [ Window
                            { PartitionBy = [ "p" ]
                              OrderBy = [ "ord", Asc ]
                              Fn = fn
                              Of = "v"
                              As = "w" } ]
                      windowSrc
                  |> okTable

              expectOracle "rolling sum: a leading null run, order-sensitive sums" oWindowRollingsum (window RollingSum)
              expectOracle "rolling mean" oWindowRollingmean (window RollingMean)

              expectOracle
                  "row number: input order restored across interleaved partitions"
                  oWindowRownumber
                  (window RowNumber)

              expectOracle "cumulative sum is untouched" oWindowCumulsum (window CumulSum) ]

// ---- Phase 265 — token equality under the partitioning verbs ----
//
// `GroupBy`, `Distinct`, `Intersect`/`Except`, `Pivot`'s index groups, `Window`'s partitions and the
// seam's maintained grouping partition through one internal comparer rather than through minted
// token strings. The law: two cells land in ONE group exactly when their `cellToken`s are the same
// string. It is asserted through each verb's public behaviour over a pair of one-cell rows, so it
// holds the comparer's equality AND its hash — a hash table whose hash split two equal cells would
// report two groups — and it holds the wiring: a verb keyed on the join's `cellEq` relation instead
// would merge `Int 1` with `Float 1.0` and split two nulls, and fail here.

/// Cells drawn to reach every case of the token: both zeroes, two `NaN` bit patterns, both
/// infinities, `Int` against `Float` of equal value, adjacent floats, equal strings under the three
/// string tags, strings that spell another tag's token, the `int32` extremes, and `Null`.
let private tokenCasePool: Cell list =
    [ Int 0
      Int 1
      Int -1
      Int System.Int32.MaxValue
      Int System.Int32.MinValue
      Float 0.0
      Float -0.0
      Float 1.0
      Float -1.0
      Float 0.1
      Float(0.1 + 0.2)
      Float 0.3
      Float nan
      Float(System.BitConverter.Int64BitsToDouble 0x7ff8000000000001L)
      Float infinity
      Float -infinity
      Float System.Double.Epsilon
      Float System.Double.MaxValue
      Float 1.0000000000000002
      Float 1e16
      Float(1e16 + 2.0)
      Float 2147483647.0
      Bool true
      Bool false
      Str ""
      Str "a"
      Str "1"
      Str "i:1"
      Str "NaN"
      Str "2026-01-01"
      Date "2026-01-01"
      Date "a"
      Timestamp "2026-01-01"
      Timestamp "a"
      Null ]

/// A seeded draw of further cells, crowded into small ranges so that equal tokens recur: integers,
/// floats that are sometimes integral and sometimes a negative zero, and short strings under all
/// three string tags.
let private drawnCells (seed: int) (count: int) : Cell list =
    let mutable state = uint32 seed

    let next (bound: int) =
        state <- state * 1664525u + 1013904223u
        int ((state >>> 8) % uint32 bound)

    [ for _ in 1..count ->
          match next 7 with
          | 0 -> Int(next 5 - 2)
          | 1 -> Float(float (next 5 - 2))
          | 2 -> Float(float (next 9 - 4) / 4.0)
          | 3 -> Str(string (char (int 'a' + next 3)))
          | 4 -> Date(string (char (int 'a' + next 3)))
          | 5 -> Timestamp(string (char (int 'a' + next 3)))
          | _ -> if next 2 = 0 then Null else Float -0.0 ]

/// The type under which ONE column holds both `a` and `b` (Phase 423): the widening join of their
/// types where one exists, else the string type — under which a cell of another family is drawn
/// absent by `KitColumn.create`. Core `1.0.0`'s column is a typed vector, so the token law is
/// stated over the cells AS THE COLUMN HOLDS THEM: an int in a float column is the float, and two
/// cells no one column holds are two absences.
let private holdingType (a: Cell) (b: Cell) : ColumnType =
    match Cell.typeOf a, Cell.typeOf b with
    | Some x, Some y when x = y -> x
    | Some x, Some y when ColumnType.widens x y -> y
    | Some x, Some y when ColumnType.widens y x -> x
    | Some x, None
    | None, Some x -> x
    | _ -> StringType

/// One partition count per verb, for the two-row frame `[a; b]` (or `a` against `b` for the set
/// operations): 1 when the verb put the two cells together, 2 when it kept them apart — beside
/// the two cells as the key column holds them, which is what the law's tokens are read from.
let private partitionsBy (a: Cell) (b: Cell) : (Cell * Cell) * (string * int) list =
    let ty = holdingType a b
    let key = column "k" ty [ a; b ]

    let held =
        match Column.toCells key with
        | [ ha; hb ] -> ha, hb
        | other -> failtestf "the key column holds %A" other

    let pair: Table =
        tbl
            [ Field.create "id" StringType
              Field.create "k" ty
              Field.create "o" StringType
              Field.create "v" IntType ]
            [ column "id" StringType [ Str "r0"; Str "r1" ]
              key
              column "o" StringType [ Str "x"; Str "x" ]
              column "v" IntType [ Int 1; Int 2 ] ]

    // The one-row tables for the set verbs hold the cells AS THE PAIR HOLDS THEM: a cell the pair
    // drew absent (no one type holds it beside the other) is absent here too, where alone it would
    // have been held under its own type.
    let one (c: Cell) : Table =
        tbl [ Field.create "k" ty ] [ column "k" ty [ c ] ]

    let a, b = held

    let rows (r: Result<Table, EvalError>) = r |> okTable |> Table.rowCount

    let countGroups =
        GroupBy(
            [ "k" ],
            [ { Name = "n"
                Fn = Count
                Of = "v"
                Weight = None } ]
        )

    let windowTogether =
        let t =
            DataFrame.evalPipeline
                [ Window
                      { PartitionBy = [ "k" ]
                        OrderBy = [ "v", Asc ]
                        Fn = RowNumber
                        Of = "v"
                        As = "rn" } ]
                pair
            |> okTable

        // the second row numbers 2 exactly when it shares the first row's partition
        if cellsOf "rn" t = [ Int 1; Int 2 ] then 1 else 2

    let seamGroups =
        match Incremental.primeOn (RowIdentity.byColumn "id") [ countGroups ] pair with
        | Ok state -> Table.rowCount (Incremental.result state)
        | Error e -> failtestf "prime failed: %s" (DataFrame.errorString e)

    held,
    [ "GroupBy", rows (DataFrame.evalPipeline [ countGroups ] pair)
      "Distinct", rows (DataFrame.evalPipeline [ Project [ "k", "k" ]; Distinct ] pair)
      "Intersect", 2 - rows (DataFrame.evalPipeline [ Intersect(Embedded(one b)) ] (one a))
      "Except", 1 + rows (DataFrame.evalPipeline [ Except(Embedded(one b)) ] (one a))
      "Pivot",
      rows (
          DataFrame.evalPipeline
              [ Pivot
                    { Index = [ "k" ]
                      On = "o"
                      Values = "v"
                      Agg = Sum } ]
              pair
      )
      "Window", windowTogether
      "Incremental GroupBy", seamGroups ]

[<Tests>]
let tokenEqualityTests =
    testList
        "DataFrame.TokenEquality"
        [ testCase "the pool reaches every case the law must cover"
          <| fun _ ->
              // The pool is the law's teeth; this pins that it still has them: an Int and a Float of
              // equal value with different tokens, two zeroes with one token, two NaNs with one token,
              // one string under three tags with three tokens, and a string spelling a token.
              let tok = DataFrame.cellToken
              Expect.notEqual (tok (Int 1)) (tok (Float 1.0)) "Int 1 and Float 1.0 are two tokens"
              Expect.equal (tok (Float 0.0)) (tok (Float -0.0)) "the two zeroes are one token"

              Expect.equal
                  (tok (Float nan))
                  (tok (Float(System.BitConverter.Int64BitsToDouble 0x7ff8000000000001L)))
                  "two NaN bit patterns are one token"

              Expect.equal
                  (List.distinct [ tok (Str "a"); tok (Date "a"); tok (Timestamp "a") ]
                   |> List.length)
                  3
                  "one string under three tags is three tokens"

              Expect.notEqual (tok (Str "i:1")) (tok (Int 1)) "a string spelling a token is not that token"

          testCase "every partitioning verb puts two cells together exactly when their tokens are equal"
          <| fun _ ->
              let pool = tokenCasePool @ drawnCells 265 25
              let mutable checkedPairs = 0
              let mutable together = 0

              for a in pool do
                  for b in pool do
                      // The tokens of the cells as the key column HOLDS them (Core `1.0.0`, Phase
                      // 423): `Int 1` beside `Float 1.0` is one float column holding `1.0` twice.
                      let (ha, hb), counts = partitionsBy a b

                      let expected =
                          if DataFrame.cellToken ha = DataFrame.cellToken hb then
                              1
                          else
                              2

                      if expected = 1 then
                          together <- together + 1

                      for verb, got in counts do
                          if got <> expected then
                              failtestf
                                  "%s partitioned %A and %A (held as %A and %A) into %d group(s); their tokens say %d"
                                  verb
                                  a
                                  b
                                  ha
                                  hb
                                  got
                                  expected

                      checkedPairs <- checkedPairs + 1

              // vacuity: the pairs that must merge include more than each cell with itself
              Expect.isGreaterThan together (List.length pool) "some DISTINCT cells share a token"
              Expect.equal checkedPairs (List.length pool * List.length pool) "every pair was checked"

          testCase "a multi-column key partitions exactly as the row token does"
          <| fun _ ->
              // Two key columns, so the comparer's cell-by-cell walk and its combined hash are what
              // decide; a row whose cells match position by position is one group, and no other.
              let cells =
                  drawnCells 2651 24 @ [ Int 1; Float 1.0; Null; Float nan; Str "a"; Date "a" ]

              let n = List.length cells
              let mutable state = 7u

              let next () =
                  state <- state * 1664525u + 1013904223u
                  int ((state >>> 8) % uint32 n)

              for _ in 1..600 do
                  let a1, a2, b1, b2 = cells[next ()], cells[next ()], cells[next ()], cells[next ()]

                  // Each key column under the type that holds its two cells (Phase 423), and the
                  // row tokens read from the cells as held.
                  let k1 = column "k1" (holdingType a1 b1) [ a1; b1 ]
                  let k2 = column "k2" (holdingType a2 b2) [ a2; b2 ]

                  let expected =
                      match Column.toCells k1, Column.toCells k2 with
                      | [ ha1; hb1 ], [ ha2; hb2 ] ->
                          if DataFrame.rowTokenString [ ha1; ha2 ] = DataFrame.rowTokenString [ hb1; hb2 ] then
                              1
                          else
                              2
                      | other -> failtestf "the key columns hold %A" other

                  let t =
                      tbl
                          [ Field.create "k1" k1.Type
                            Field.create "k2" k2.Type
                            Field.create "v" IntType ]
                          [ k1; k2; column "v" IntType [ Int 1; Int 2 ] ]

                  let grouped =
                      DataFrame.evalPipeline
                          [ GroupBy(
                                [ "k1"; "k2" ],
                                [ { Name = "n"
                                    Fn = Count
                                    Of = "v"
                                    Weight = None } ]
                            ) ]
                          t
                      |> okTable
                      |> Table.rowCount

                  let distinct =
                      DataFrame.evalPipeline [ Project [ "k1", "k1"; "k2", "k2" ]; Distinct ] t
                      |> okTable
                      |> Table.rowCount

                  Expect.equal grouped expected (sprintf "GroupBy over [%A; %A] and [%A; %A]" a1 a2 b1 b2)
                  Expect.equal distinct expected (sprintf "Distinct over [%A; %A] and [%A; %A]" a1 a2 b1 b2)

          testCase "the comparer itself: equal exactly when the tokens are, and equal cells hash alike"
          <| fun _ ->
              // The verbs above observe the comparer only through a hash table, which never calls
              // `Equals` on two rows whose hashes differ — so an `Equals` that ignored a cell would
              // hide behind the hash. This case reads the comparer directly. It is internal to the
              // package (a hash table's comparer is not a consumer surface), so it is reached by
              // reflection, and a missing member fails the case rather than skipping it.
              let flags =
                  System.Reflection.BindingFlags.Static
                  ||| System.Reflection.BindingFlags.Public
                  ||| System.Reflection.BindingFlags.NonPublic

              let cellKey =
                  match typeof<JoinKind>.Assembly.GetType "Fuaran.Compute.DataFrame+CellKey" with
                  | null -> failtest "the internal CellKey module was not found"
                  | t -> t

              let memberOf (name: string) =
                  match cellKey.GetMethod(name, flags) with
                  | null -> failtestf "CellKey.%s was not found" name
                  | m -> m

              let equalsM = memberOf "equals"
              let hashM = memberOf "hashCell"

              let rowComparer =
                  match cellKey.GetProperty("row", flags) with
                  | null -> failtest "CellKey.row was not found"
                  | p -> p.GetValue null :?> System.Collections.Generic.IEqualityComparer<Cell[]>

              let equals (a: Cell) (b: Cell) =
                  equalsM.Invoke(null, [| box a; box b |]) :?> bool

              let hashOf (c: Cell) = hashM.Invoke(null, [| box c |]) :?> int

              let pool = tokenCasePool @ drawnCells 2652 25

              for a in pool do
                  for b in pool do
                      let tokensEqual = DataFrame.cellToken a = DataFrame.cellToken b

                      if equals a b <> tokensEqual then
                          failtestf "equals %A %A = %b, but the tokens say %b" a b (not tokensEqual) tokensEqual

                      if tokensEqual && hashOf a <> hashOf b then
                          failtestf "%A and %A are equal but hash apart" a b

              // Rows: every pair over a small cell set, lengths one to three, including rows that
              // agree on a prefix and differ after it — the case a short-circuiting walk gets wrong.
              let small =
                  [ Int 1; Float 1.0; Float -0.0; Float 0.0; Float nan; Null; Str "a"; Date "a" ]

              let rows =
                  [ for x in small -> [| x |] ]
                  @ [ for x in small do
                          for y in small -> [| x; y |] ]
                  @ [ for y in small -> [| Int 1; Str "a"; y |] ]

              for r1 in rows do
                  for r2 in rows do
                      let tokensEqual =
                          DataFrame.rowTokenString (List.ofArray r1) = DataFrame.rowTokenString (List.ofArray r2)

                      if rowComparer.Equals(r1, r2) <> tokensEqual then
                          failtestf "row Equals %A %A disagrees with the row tokens (%b)" r1 r2 tokensEqual

                      if tokensEqual && rowComparer.GetHashCode r1 <> rowComparer.GetHashCode r2 then
                          failtestf "rows %A and %A are equal but hash apart" r1 r2

          testCase "groups come out in first-appearance order with the first row's key cells"
          <| fun _ ->
              // -0.0 opens the zero group and 0.0 joins it; the output carries the OPENER's cell.
              let t =
                  tbl
                      [ Field.create "k" FloatType; Field.create "v" IntType ]
                      [ column "k" FloatType [ Float -0.0; Float nan; Float 0.0; Float 2.0; Float nan ]
                        column "v" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5 ] ]

              let out =
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [ "k" ],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "v"
                                Weight = None } ]
                        ) ]
                      t
                  |> okTable

              let keys = cellsOf "k" out |> List.map DataFrame.cellToken
              Expect.equal keys (List.map DataFrame.cellToken [ Float -0.0; Float nan; Float 2.0 ]) "opener order"
              Expect.equal (cellsOf "s" out) [ Int 4; Int 7; Int 4 ] "members in frame order"

              // the opener's cell itself, not a canonical representative: its sign survives
              match cellsOf "k" out with
              | Float z :: _ -> Expect.isTrue (System.Double.IsNegative z) "the -0.0 that opened the group"
              | other -> failtestf "unexpected key cells %A" other ]

// ---- Phase 266: the compiled expression form and the static typer ------------------------------
//
// `evalFilter` and `evalDerive` compile a step's expression once into a closure tree and run it
// per row; `evalExprInRow` stays the reference. The law below holds the two together over generated
// (schema, expression, row) triples, cell for cell and error for error, and guards its own sample:
// every typed kernel and the boxed fall-back must be reached, present cells and nulls and errors
// must all occur, or the green proves less than it says.

/// The schema every generated expression is typed against: two columns per family, so a binary
/// node can draw both operands from one family and reach the family's kernel.
let private typedSchema: Schema =
    [ Field.create "i" IntType
      Field.create "j" IntType
      Field.create "f" FloatType
      Field.create "g" FloatType
      Field.create "s" StringType
      Field.create "t" StringType
      Field.create "d" DateType
      Field.create "e" DateType
      Field.create "ts" (TimestampType TimeUnit.Seconds)
      Field.create "tt" (TimestampType TimeUnit.Seconds)
      Field.create "b" BoolType
      Field.create "c" BoolType
      // Phase 277 — the exact decimal, which no typed kernel carries: every node over it is boxed.
      Field.create "m" DecimalType
      Field.create "n" DecimalType ]

let private typedEnv: Map<string, Cell> =
    Map.ofList [ "p", Int 7; "q", Str "ab"; "pf", Float 2.5; "pn", Null ]

/// A cell of any family, for a literal or a cell that disagrees with its column's declared type.
let private anyCell (rng: System.Random) : Cell =
    match rng.Next 12 with
    | 0 -> Null
    | 1 -> Int(rng.Next(-5, 6))
    | 2 ->
        Int(
            if rng.Next 2 = 0 then
                System.Int32.MaxValue
            else
                System.Int32.MinValue
        )
    | 3 -> Float(float (rng.Next(-20, 21)) / 4.0)
    | 4 -> Float(if rng.Next 2 = 0 then nan else infinity)
    | 5 -> Float 0.0
    | 6 -> Str [ ""; "ab"; "abc"; "b"; "2024-01-05"; "12"; "x" ].[rng.Next 7]
    | 7 -> Date [ "2024-01-05"; "2024-02-29"; "1999-12-31" ].[rng.Next 3]
    | 8 -> Timestamp [ "2024-01-05T10:00:00Z"; "2024-01-05T09:59:59Z" ].[rng.Next 2]
    | 9 -> Bool(rng.Next 2 = 0)
    | 10 -> Int 0
    | 11 when rng.Next 2 = 0 -> Decimal [ "0"; "1.5"; "-0.25"; "12"; "0.1" ].[rng.Next 5]
    | _ -> Str "ab"

/// A cell conforming to a column type.
let private conformingCell (rng: System.Random) (ty: ColumnType) : Cell =
    match ty with
    | IntType ->
        Int(
            if rng.Next 10 = 0 then
                System.Int32.MaxValue
            else
                rng.Next(-5, 6)
        )
    | FloatType ->
        match rng.Next 8 with
        | 0 -> Float nan
        | 1 -> Float -0.0
        | 2 -> Float infinity
        | _ -> Float(float (rng.Next(-20, 21)) / 4.0)
    | StringType -> Str [ ""; "ab"; "abc"; "b"; "2024-01-05"; "12" ].[rng.Next 6]
    | DateType -> Date [ "2024-01-05"; "2024-02-29"; "1999-12-31" ].[rng.Next 3]
    | TimestampType _ -> Timestamp [ "2024-01-05T10:00:00Z"; "2024-01-05T09:59:59Z" ].[rng.Next 2]
    | BoolType -> Bool(rng.Next 2 = 0)
    | DecimalType -> Decimal [ "0"; "1.5"; "-0.25"; "12"; "0.1"; "-3"; "100.005" ].[rng.Next 7]
    | Int64Type ->
        Int64(
            if rng.Next 10 = 0 then
                9007199254740993L
            else
                int64 (rng.Next(-5, 6))
        )

/// A row over `typedSchema`: mostly conforming cells, some nulls, and now and then a cell that
/// disagrees with its column — the case a typed kernel must hand to the reference arm.
let private typedRow (rng: System.Random) : Cell[] =
    typedSchema
    |> List.map (fun field ->
        let ty = field.Type

        match rng.Next 20 with
        | 0 -> anyCell rng
        | 1
        | 2
        | 3 -> Null
        | _ -> conformingCell rng ty)
    |> List.toArray

let private colsOfType (ty: ColumnType) : string list =
    typedSchema
    |> List.filter (fun f -> f.Type = ty)
    |> List.map (fun (f: Field) -> f.Name)

let private pick (rng: System.Random) (xs: 'a list) : 'a = List.item (rng.Next(List.length xs)) xs

let private allBinOps: BinOp list =
    [ Add
      Sub
      Mul
      Div
      Mod
      Eq
      Ne
      Lt
      Le
      Gt
      Ge
      And
      Or
      Contains
      StartsWith
      EndsWith ]

let private allFns: ScalarFn list =
    [ Abs
      Round
      Floor
      Ceil
      Length
      Lower
      Upper
      Substr
      DatePart
      Concat
      Trim
      Replace
      DateDiffDays
      Sqrt
      Least
      Greatest
      IndexOf
      Pow
      Exp
      Ln
      Log10
      DateTrunc ]

let private allTypes: ColumnType list =
    [ IntType
      FloatType
      StringType
      DateType
      TimestampType TimeUnit.Seconds
      BoolType
      DecimalType ]

/// A generated expression of bounded depth. Binary nodes draw their operands from one family two
/// times in three, so the typed kernels are reached often; the rest of the draws mix families and
/// node kinds freely, so the boxed arm, the error paths and the mixed typings are reached too.
let rec private genExpr (rng: System.Random) (depth: int) : ColExpr =
    let leaf () =
        match rng.Next 10 with
        | 0 -> Lit(anyCell rng)
        | 1 -> Param(pick rng [ "p"; "q"; "pf"; "pn"; "unbound" ])
        | 2 when rng.Next 6 = 0 -> Now NowGrain.Date
        | _ -> Col(pick rng (List.map (fun (f: Field) -> f.Name) typedSchema))

    let familyCol (ty: ColumnType) = Col(pick rng (colsOfType ty))

    if depth <= 0 then
        leaf ()
    else
        let sub () = genExpr rng (depth - 1)

        match rng.Next 16 with
        | 0
        | 1
        | 2
        | 3
        | 4 ->
            let op = pick rng allBinOps

            if rng.Next 3 = 0 then
                Binary(op, sub (), sub ())
            else
                let family =
                    match op with
                    | Add
                    | Sub
                    | Mul
                    | Mod
                    | Div -> pick rng [ IntType; IntType; FloatType; DecimalType ]
                    | Eq
                    | Ne
                    | Lt
                    | Le
                    | Gt
                    | Ge -> pick rng allTypes
                    | And
                    | Or -> BoolType
                    | Contains
                    | StartsWith
                    | EndsWith -> StringType

                let operand () =
                    match rng.Next 6 with
                    | 0 -> sub ()
                    | 1 -> Lit(conformingCell rng family)
                    | 2 when family = IntType -> familyCol FloatType
                    | 3 when family = DecimalType -> familyCol IntType
                    | _ -> familyCol family

                Binary(op, operand (), operand ())
        | 5 -> not' (sub ())
        | 6 -> Coalesce(List.init (rng.Next 4) (fun _ -> sub ()))
        | 7 -> Case(List.init (1 + rng.Next 2) (fun _ -> sub (), sub ()), sub ())
        | 8 -> cast (pick rng allTypes) (sub ())
        | 9
        | 10 -> ApplyFn(pick rng allFns, List.init (rng.Next 4) (fun _ -> sub ()))
        | 11 -> inList (sub ()) (List.init (rng.Next 4) (fun _ -> sub ()))
        | 12 -> isNull' (sub ())
        | 13 -> inParam (sub ()) (pick rng [ "p"; "unbound" ])
        // Phase 277 — the two rounding nodes, at a literal scale, an out-of-range one, and a
        // param scale bound to an int and to a string.
        | _ ->
            let rounding =
                { Scale = pick rng [ Slot.Lit 0; Slot.Lit 2; Slot.Lit 1001; Slot.Param "p"; Slot.Param "q" ]
                  Mode =
                    pick
                        rng
                        [ RoundingMode.HalfEven
                          RoundingMode.HalfUp
                          RoundingMode.HalfDown
                          RoundingMode.Up
                          RoundingMode.Down
                          RoundingMode.Ceiling
                          RoundingMode.Floor ] }

            let operand () =
                if rng.Next 2 = 0 then
                    sub ()
                else
                    familyCol (pick rng [ DecimalType; IntType; FloatType ])

            if rng.Next 2 = 0 then
                Quotient(operand (), operand (), rounding)
            else
                Rounded(operand (), rounding)

/// Two evaluation outcomes agree when both are the same error, or both are cells with one token
/// (`NaN` is not equal to itself structurally, and is one token).
let private sameOutcome (a: Result<Cell, EvalError>) (b: Result<Cell, EvalError>) : bool =
    match a, b with
    // By token, and a float also by its bits: since Phase 404 both forms emit one NaN, so a NaN's
    // sign or payload is part of the answer they must agree on.
    | Ok x, Ok y ->
        DataFrame.cellToken x = DataFrame.cellToken y
        && (match x, y with
            | Float p, Float q -> System.BitConverter.DoubleToInt64Bits p = System.BitConverter.DoubleToInt64Bits q
            | _ -> true)
    | Error e1, Error e2 -> e1 = e2
    | _ -> false

/// A one-row table over the typed schema. A cell that disagrees with its column's declared type is
/// held under its OWN type beneath the declared field (Core `1.0.0`, Phase 423): the one-row column
/// disagrees with its schema entry wholly, which is the one disagreement a `Table` still holds and
/// the frame reads boxed — so the mistyped-cell fall-back of the compiled tree is still reached.
let private oneRowTable (row: Cell[]) : Table =
    { Schema = typedSchema
      Columns =
        typedSchema
        |> List.mapi (fun i f ->
            let c = row[i]
            let held = column f.Name f.Type [ c ]

            // A cell the declared type holds (as itself, or widened: an int in a float column is
            // the float) stays held; one it does not — drawn absent by the builder — is the
            // one-row column of its own type.
            match Column.toCells held with
            | [ Null ] when c <> Null -> column f.Name (Cell.typeOf c |> Option.get) [ c ]
            | _ -> held) }

/// The compiled evaluation of one (expression, row), through the internal entry the steps use:
/// the row as a one-row frame (Phase 267 — a conforming column unpacks typed and reaches the
/// vector path; a column holding a disagreeing cell stays boxed and reaches the cell path), the
/// expression compiled over it, and the tree run at its one physical row.
let private compiledOutcome (e: ColExpr) (row: Cell[]) : Result<Cell, EvalError> * DataFrame.Kernel list =
    let frame = Frame.ofTable (oneRowTable row)

    let compiled =
        DataFrame.compileExpr frame (DataFrame.resolveExpr typedEnv typedSchema e)

    DataFrame.runCompiled compiled 0, compiled.Kernels

let private referenceOutcome (e: ColExpr) (row: Cell[]) : Result<Cell, EvalError> =
    DataFrame.evalExprInRow typedEnv typedSchema (List.ofArray row) e

/// The row as a one-row TABLE holds it (Core `1.0.0`, Phase 423): an int drawn into a float column
/// is the float, and a cell no column of the declared type holds is absent. The reference and the
/// compiled form are compared over this row, which is the only row both can see.
let private asHeld (row: Cell[]) : Cell[] =
    (oneRowTable row).Columns
    |> List.map (fun c -> List.head (Column.toCells c))
    |> Array.ofList

/// The kernel a binary node over two columns of a type compiles to, with conforming cells.
let private kernelCases: (DataFrame.Kernel * BinOp * ColumnType) list =
    [ DataFrame.IntArith, Add, IntType
      DataFrame.IntArith, Mod, IntType
      DataFrame.FloatArith, Mul, FloatType
      DataFrame.FloatArith, Div, IntType
      DataFrame.NumCompare, Lt, FloatType
      DataFrame.NumCompare, Ge, IntType
      DataFrame.OrdinalCompare, Gt, StringType
      DataFrame.OrdinalCompare, Eq, DateType
      DataFrame.OrdinalCompare, Le, TimestampType TimeUnit.Seconds
      DataFrame.StrPredicate, Contains, StringType
      DataFrame.Logical, And, BoolType
      DataFrame.Logical, Or, BoolType ]

[<Tests>]
let compiledExprLaws =
    testList
        "DataFrame.CompiledExpr"
        [ testCase "the compiled form equals evalExprInRow cell for cell and error for error over generated triples"
          <| fun _ ->
              let rng = System.Random 266
              let kernelHits = System.Collections.Generic.Dictionary<DataFrame.Kernel, int>()
              let mutable present = 0
              let mutable nulls = 0
              let mutable errors = 0
              let mutable checkedTriples = 0

              for _ in 1..4000 do
                  let e = genExpr rng (rng.Next 5)
                  let row = asHeld (typedRow rng)
                  let expected = referenceOutcome e row
                  let actual, kernels = compiledOutcome e row

                  if not (sameOutcome expected actual) then
                      failtestf "compiled %A differs from the reference %A on expr=%A row=%A" actual expected e row

                  // The step loops are the compiled form's real callers: a one-row `Derive` must
                  // produce the same cell or the same error, and a one-row `Filter` must keep the
                  // row exactly when the reference says `Bool true`.
                  let derived =
                      DataFrame.evalPipelineInEnv typedEnv [ Derive("out", e) ] (oneRowTable row)
                      |> Result.map (fun t -> List.head (cellsOf "out" t))

                  // Phase 338: an expression whose own arms put a float beside a decimal is refused
                  // by name as a DERIVE on every frame, whatever this row's cell is.
                  if DataFrame.mixesFloatDecimal typedSchema e then
                      if derived <> Error(DataFrame.floatBesideDecimal "out") then
                          failtestf "Derive %A was not refused statically on expr=%A row=%A" derived e row
                  elif not (sameOutcome expected derived) then
                      failtestf "Derive %A differs from the reference %A on expr=%A row=%A" derived expected e row

                  let filtered =
                      DataFrame.evalPipelineInEnv typedEnv [ Filter e ] (oneRowTable row)
                      |> Result.map Table.rowCount

                  let expectedRows =
                      expected
                      |> Result.map (fun c ->
                          match c with
                          | Bool true -> 1
                          | _ -> 0)

                  if filtered <> expectedRows then
                      failtestf
                          "Filter kept %A rows, the reference says %A, on expr=%A row=%A"
                          filtered
                          expectedRows
                          e
                          row

                  checkedTriples <- checkedTriples + 1

                  for k in kernels do
                      kernelHits[k] <-
                          (match kernelHits.TryGetValue k with
                           | true, n -> n + 1
                           | _ -> 1)

                  match expected with
                  | Ok Null -> nulls <- nulls + 1
                  | Ok _ -> present <- present + 1
                  | Error _ -> errors <- errors + 1

              // Adequacy: the boxed fall-back and every typed kernel compiled into the sample, and the
              // three outcome classes all occurred — a law over a sample missing any of them is a
              // green that proves less than it claims.
              let hits (k: DataFrame.Kernel) =
                  match kernelHits.TryGetValue k with
                  | true, n -> n
                  | _ -> 0

              for k in
                  [ DataFrame.IntArith
                    DataFrame.FloatArith
                    DataFrame.NumCompare
                    DataFrame.OrdinalCompare
                    DataFrame.StrPredicate
                    DataFrame.Logical
                    DataFrame.Boxed ] do
                  Expect.isGreaterThan (hits k) 30 (sprintf "the sample reached kernel %A" k)

              Expect.isGreaterThan checkedTriples 3999 "every triple was checked"
              Expect.isGreaterThan present 400 "present cells occurred"
              Expect.isGreaterThan nulls 200 "nulls occurred"
              Expect.isGreaterThan errors 200 "errors occurred"

          testCase
              "each typed kernel's fast path, its null propagation and its mistyped-cell fall-back match the reference"
          <| fun _ ->
              let rng = System.Random 2660

              for kernel, op, ty in kernelCases do
                  let cols = colsOfType ty
                  let a, b = List.head cols, List.item 1 cols
                  let ai = typedSchema |> List.findIndex (fun f -> f.Name = a)
                  let bi = typedSchema |> List.findIndex (fun f -> f.Name = b)
                  let e = Binary(op, col a, col b)

                  let check (label: string) (row: Cell[]) (classify: Result<Cell, EvalError> -> bool) =
                      let expected = referenceOutcome e row
                      let actual, kernels = compiledOutcome e row
                      Expect.equal kernels [ kernel ] (sprintf "%A over %s compiles to its kernel" op label)

                      if not (sameOutcome expected actual) then
                          failtestf "%A %s: compiled %A, reference %A, row %A" op label actual expected row

                      Expect.isTrue (classify expected) (sprintf "%A %s reached the outcome it targets" op label)

                  for _ in 1..40 do
                      // conforming cells on both sides: the fast path, answering a present cell
                      let row = typedRow rng
                      row[ai] <- conformingCell rng ty
                      row[bi] <- conformingCell rng ty

                      check "fast path" row (fun r ->
                          match r with
                          | Ok Null -> op = Div || op = Mod // a zero divisor answers null
                          | Ok _ -> true
                          | Error _ -> ty = IntType && (op = Add || op = Mul)) // int32 overflow

                      // a null operand: null propagates (the logical pair three-valued)
                      let row = typedRow rng
                      row[ai] <- Null
                      row[bi] <- conformingCell rng ty
                      check "null operand" row (fun _ -> true)

                      // a cell disagreeing with its column: the kernel hands the pair to the arm
                      let row = typedRow rng
                      row[ai] <- Str "not what the column declares"
                      row[bi] <- conformingCell rng ty
                      check "mistyped cell" row (fun _ -> true)

          testCase
              "the first error in row order is the one a Derive reports, and the first in a row the one a row reports"
          <| fun _ ->
              let t =
                  tbl
                      [ Field.create "x" IntType; Field.create "s" StringType ]
                      [ column "x" IntType [ Int 1; Int System.Int32.MaxValue; Null; Int 3 ]
                        column "s" StringType [ Str "a"; Str "b"; Str "c"; Str "d" ] ]

              // row 2 overflows; row 4 would too, and row 3 is null: row 2's error is the answer.
              match DataFrame.evalPipeline [ Derive("y", col "x" .+ litInt 1) ] t with
              | Error(OverflowError d) -> Expect.stringContains d "add overflowed" "row 2's overflow"
              | other -> failtestf "expected the overflow, got %A" other

              // Left operand first: the arithmetic type error, not the cast's, though both fail.
              let e = col "s" .+ litInt 1 .+ cast IntType (litStr "zz")

              match DataFrame.evalPipeline [ Derive("y", e) ] t with
              | Error(TypeError d) -> Expect.equal d "arithmetic on a non-numeric operand" "the left error"
              | other -> failtestf "expected the left operand's error, got %A" other

              // A filter stops at the erroring row as well, whatever rows follow.
              match DataFrame.evalPipeline [ Filter(col "x" .> litStr "1") ] t with
              | Error(TypeError _) -> ()
              | other -> failtestf "expected a comparison error, got %A" other

          testCase "a compiled tree is reusable across rows: an error on one row leaves the next row's answer intact"
          <| fun _ ->
              // The error is a cast the string refuses (Phase 423): Core `1.0.0`'s table cannot hold
              // a string in the int column `i`, which is where the mistyped cell sat before.
              let e = cast IntType (col "s") .+ litInt 1
              let bad = typedRow (System.Random 1)
              bad[4] <- Str "x"
              let good = typedRow (System.Random 2)
              good[4] <- Str "41"

              // One frame holding both rows (Phase 267): the cast keeps the tree on the cell path at
              // both physical rows, and the slot must reset between them.
              let frame =
                  Frame.ofTable
                      { Schema = typedSchema
                        Columns = typedSchema |> List.mapi (fun i f -> column f.Name f.Type [ bad[i]; good[i] ]) }

              let compiled =
                  DataFrame.compileExpr frame (DataFrame.resolveExpr typedEnv typedSchema e)

              Expect.isError (DataFrame.runCompiled compiled 0) "the bad row errors"
              Expect.equal (DataFrame.runCompiled compiled 1) (Ok(Int 42)) "the good row answers"
              Expect.isError (DataFrame.runCompiled compiled 0) "and errors again"

          testCase "a 129-node integer expression compiles to a chain of integer kernels and equals the reference"
          <| fun _ ->
              // Sixteen levels of alternating addition and subtraction over two int columns — the
              // deep shape the scaling suite times — over rows with nulls and one mistyped cell.
              let rec nest n e =
                  if n = 0 then
                      e
                  else
                      nest (n - 1) (e .+ (col "j" .+ litInt 2) .- (col "j" .+ litInt 1))

              let e = nest 16 (col "i")
              let rng = System.Random 129

              for _ in 1..200 do
                  let row = typedRow rng
                  let expected = referenceOutcome e row
                  let actual, kernels = compiledOutcome e row
                  Expect.equal (List.length kernels) 64 "sixty-four binary nodes"
                  Expect.isTrue (kernels |> List.forall ((=) DataFrame.IntArith)) "every node is the integer kernel"

                  if not (sameOutcome expected actual) then
                      failtestf "compiled %A differs from the reference %A on row %A" actual expected row

          testCase "a Derive and a Filter over many rows run as loops: 50,000 rows evaluate"
          <| fun _ ->
              let n = 50_000

              let t =
                  tbl [ Field.create "x" IntType ] [ column "x" IntType [ for k in 1..n -> Int k ] ]

              let out =
                  DataFrame.evalPipeline [ Derive("y", col "x" .* litInt 2); Filter(col "y" .> litInt n) ] t
                  |> okTable

              Expect.equal (Table.rowCount out) (n / 2) "half the rows pass" ]

// ---- Phase 266: the typer ----------------------------------------------------------------------

[<Tests>]
let exprTypingTests =
    testList
        "DataFrame.Typing"
        [ testCase "the typer decides each family from the schema and declines what the schema does not decide"
          <| fun _ ->
              let cases: (string * ColExpr * ColumnType option) list =
                  [ "int + int", col "i" .+ col "j", Some IntType
                    "int + float", col "i" .+ col "f", Some FloatType
                    "int / int", col "i" ./ col "j", Some FloatType
                    "float mod", col "f" .% col "j", None
                    "str + int", col "s" .+ col "i", None
                    "int < float", col "i" .< col "f", Some BoolType
                    "str = str", col "s" .= col "t", Some BoolType
                    "str = date", col "s" .= col "d", None
                    "contains", contains (col "s") (litStr "a"), Some BoolType
                    "and", and' (col "b") (col "c"), Some BoolType
                    "and null literal", and' (col "b") litNull, Some BoolType
                    "not bool", not' (col "b"), Some BoolType
                    "not int", not' (col "i"), None
                    "null literal", litNull, None
                    "null + int", litNull .+ col "i", None
                    "param", param "p", None
                    "now", Now NowGrain.Date, None
                    "unknown column", col "nope", None
                    "coalesce same", coalesce [ col "i"; litInt 0 ], Some IntType
                    "coalesce mixed", coalesce [ col "i"; col "f" ], None
                    "case null else", Case([ col "b", col "s" ], litNull), Some StringType
                    "case mixed arms", Case([ col "b", col "s" ], col "i"), None
                    "cast from string", cast IntType (col "s"), Some IntType
                    "in list", inList (col "i") [ litInt 1 ], Some BoolType
                    "is null", isNull' (col "nope"), Some BoolType
                    "concat", ApplyFn(Concat, [ col "s"; col "i" ]), Some StringType
                    "length", ApplyFn(Length, [ col "s" ]), Some IntType
                    "abs int", ApplyFn(Abs, [ col "i" ]), Some IntType
                    "abs float", ApplyFn(Abs, [ col "f" ]), Some FloatType
                    "abs str", ApplyFn(Abs, [ col "s" ]), None
                    "round", ApplyFn(Round, [ col "i" ]), Some FloatType
                    // Phase 413: an undecided operand may be a decimal, which `Round` answers as one.
                    "round of a param", ApplyFn(Round, [ param "p" ]), None
                    "floor of an undecided join", ApplyFn(Floor, [ coalesce [ col "i"; col "f" ] ]), None
                    "ceil of a name the schema lacks", ApplyFn(Ceil, [ col "nope" ]), None
                    "round of a null literal", ApplyFn(Round, [ litNull ]), None
                    "least mixed", ApplyFn(Least, [ col "i"; col "f" ]), None
                    "greatest ints", ApplyFn(Greatest, [ col "i"; col "j" ]), Some IntType
                    "wrong arity", ApplyFn(Length, [ col "s"; col "t" ]), None
                    "date diff", ApplyFn(DateDiffDays, [ col "d"; col "e" ]), Some IntType ]

              for label, e, expected in cases do
                  Expect.equal (DataFrame.typeOf typedSchema e) expected label

          testCase "a Derive's column type is the typer's wherever it decides (Phase 338)"
          <| fun _ ->
              let cases: (string * ColExpr * ColumnType option) list =
                  [ "strings", ApplyFn(Concat, [ col "s"; litStr "!" ]), Some StringType
                    "null literal", litNull, Some StringType
                    "a name the schema lacks", col "nope", None
                    "ints", col "i" .+ litInt 1, Some IntType
                    "bools", col "i" .> litInt 1, Some BoolType
                    "cast to string", cast StringType (col "i"), Some StringType
                    "cast to int", cast IntType (col "s"), Some IntType
                    "an int beside a float, which the exact typer keeps apart",
                    Case([ col "i" .> litInt 1, litInt 1 ], litFloat 2.5),
                    None
                    "param", param "p", None ]

              for label, e, expected in cases do
                  Expect.equal (DataFrame.derivedColumnType typedSchema e) expected label

          testCase
              "SchemaWalk types every decided Derive, keeps None where the cells decide, and agrees with evaluation on empty and full frames"
          <| fun _ ->
              let walk (pipeline: Transform list) =
                  SchemaWalk.ofPipeline people.Schema pipeline

              Expect.equal
                  (SchemaWalk.typeOf "tag" (walk [ Derive("tag", ApplyFn(Upper, [ col "dept" ])) ]))
                  (Some StringType)
                  "an upper-cased string column is typed"

              Expect.equal
                  (SchemaWalk.typeOf "raise" (walk [ Derive("raise", col "salary" .+ litInt 10) ]))
                  (Some IntType)
                  "an integer derive is an int on every frame, an empty one included (Phase 338)"

              Expect.equal
                  (SchemaWalk.typeOf "salary" (walk [ Derive("salary", cast StringType (col "salary")) ]))
                  (Some StringType)
                  "a retype in place through a string cast is typed"

              Expect.equal
                  (SchemaWalk.typeOf "n" (walk [ Derive("n", litNull) ]))
                  (Some StringType)
                  "an all-null derive is String, as the evaluator's fall-back makes it"

              // Over an OPEN knowledge the walk cannot see `dept`, so a derive OF it is undecided —
              // while an `Upper` of it is still a string on every row it answers at all, whatever
              // `dept` turns out to be: the typing is a claim about present values, never about
              // which rows error.
              let openKnowledge = SchemaKnowledge.AtLeast([], "declared nothing")

              let overOpen (expr: ColExpr) =
                  SchemaWalk.ofTransform SchemaWalk.noSources openKnowledge (Derive("u", expr))
                  |> SchemaWalk.typeOf "u"

              Expect.equal (overOpen (col "dept")) None "a column the walk cannot see leaves the derive undecided"

              Expect.equal
                  (overOpen (ApplyFn(Upper, [ col "dept" ])))
                  (Some StringType)
                  "a string function of it is a string whenever it is a value"

              // The claim holds where it is made: an emptied frame and a full one give the walk's type.
              for e in [ ApplyFn(Upper, [ col "dept" ]); col "salary" .+ litInt 10 ] do
                  for pipeline in [ [ Filter(litBool false); Derive("tag", e) ]; [ Derive("tag", e) ] ] do
                      let evaluated = run pipeline |> okTable
                      let actual = evaluated.Schema |> List.find (fun f -> f.Name = "tag") |> _.Type

                      Expect.equal (SchemaWalk.typeOf "tag" (walk pipeline)) (Some actual) "walk and evaluator agree"

          // Phase 413's law, over GENERATED expressions rather than a menu: wherever an evaluation
          // decides a derive's column (`derivedTypingIn` — over the schema, or over the schema and
          // the params), the column takes that type over a populated, an empty and an all-null
          // frame alike, every present cell is of it or widens into it, and where the schema alone
          // decides it the static schema (`SchemaWalk`) names the same type.
          testCase "a decided derive types its column the same over a full, an empty and an all-null frame (Phase 413)"
          <| fun _ ->
              let rng = System.Random 413
              let mutable staticDecided = 0
              let mutable paramsDecided = 0
              let mutable decimalByParams = 0

              let envs =
                  [ typedEnv
                    typedEnv
                    |> Map.add "p" (Decimal "1.5")
                    |> Map.add "pf" (Int 3)
                    |> Map.add "pn" (Bool true) ]

              let allNull = oneRowTable (typedSchema |> List.map (fun _ -> Null) |> Array.ofList)

              for _ in 1..3000 do
                  // A third of the draws put a rounding function over a generated operand: the
                  // shape whose float typing over an undecided operand Phase 413 withdrew.
                  let e =
                      if rng.Next 3 = 0 then
                          ApplyFn(pick rng [ Round; Floor; Ceil ], [ genExpr rng (rng.Next 4) ])
                      else
                          genExpr rng (rng.Next 5)

                  // Conforming cells only: a cell its column's type does not hold is read boxed, and
                  // the decided type is a claim about a schema's conforming frames.
                  let full =
                      oneRowTable (
                          typedSchema
                          |> List.map (fun f -> if rng.Next 6 = 0 then Null else conformingCell rng f.Type)
                          |> Array.ofList
                      )

                  for env in envs do
                      match DataFrame.derivedTypingIn env typedSchema e with
                      | DataFrame.Decided ty ->
                          let walked =
                              SchemaWalk.typeOf "out" (SchemaWalk.ofPipeline typedSchema [ Derive("out", e) ])

                          match DataFrame.derivedTyping typedSchema e with
                          | DataFrame.Decided st ->
                              staticDecided <- staticDecided + 1

                              if st <> ty || walked <> Some ty then
                                  failtestf "static %A, walked %A, evaluated %A on expr=%A" st walked ty e
                          | DataFrame.ByCells
                          | DataFrame.Refused ->
                              paramsDecided <- paramsDecided + 1

                              if ty = DecimalType then
                                  decimalByParams <- decimalByParams + 1

                              if walked.IsSome then
                                  failtestf "the walk holds no env, yet named %A on expr=%A" walked e

                          for label, pipeline, table in
                              [ "full", [ Derive("out", e) ], full
                                "empty", [ Filter(litBool false); Derive("out", e) ], full
                                "all-null", [ Derive("out", e) ], allNull ] do
                              match DataFrame.evalPipelineInEnv env pipeline table with
                              | Error _ -> ()
                              | Ok t ->
                                  let got = t.Schema |> List.find (fun f -> f.Name = "out") |> _.Type

                                  if got <> ty then
                                      failtestf
                                          "decided %A, the %s frame typed it %A, on expr=%A env=%A"
                                          ty
                                          label
                                          got
                                          e
                                          env

                                  for c in cellsOf "out" t do
                                      match Cell.typeOf c with
                                      | Some ct when not (ColumnType.widens ct ty) ->
                                          failtestf
                                              "a %A cell in a %A column over the %s frame, on expr=%A"
                                              ct
                                              ty
                                              label
                                              e
                                      | _ -> ()
                      | DataFrame.ByCells
                      | DataFrame.Refused -> ()

              // Adequacy: both halves of the rule, and the decimal a param's `Round` answers.
              Expect.isGreaterThan staticDecided 500 "derives the schema decides"
              Expect.isGreaterThan paramsDecided 50 "derives only the params decide"
              Expect.isGreaterThan decimalByParams 5 "decimal columns only the params decide" ]

// ---------------------------------------------------------------------------
//  Phase 267 — the dense columnar frame and the prepared source.
//
//  The cells every verb produces are held to the row form's by the transform
//  law vectors (byte-identical across the phase) and by every family above;
//  what is held HERE is what the representation adds: the well-formedness
//  invariant after every step of every generated pipeline, the `Table`
//  boundary's padding rule, and the one new public surface — a source prepared
//  once answers every pipeline as the reference does, and is not consumed by
//  answering.
// ---------------------------------------------------------------------------

/// A table's answer as tokens, for equality: `Float nan` is not structurally equal to itself, and
/// is one token (`sameOutcome` above makes the same choice for one cell).
let private tokenised (r: Result<Table, EvalError>) : Result<(string * string * string list) list, EvalError> =
    r
    |> Result.map (fun t ->
        t.Columns
        |> List.map (fun c -> c.Name, ColumnType.tag c.Type, (Column.toCells c) |> List.map DataFrame.cellToken))

/// A table of `n` rows over `typedSchema`, drawn from `typedRow`; with `mistype` set, one integer
/// cell is a string, so the column unpacks BOXED and the pipeline exercises the cell path.
/// A table over `typedSchema`. `mistype` makes the first column DISAGREE with its schema entry: a
/// typed column cannot hold one cell of another type (Core `1.0.0`), so the whole column is held
/// as strings — every cell's token, one of them "mistyped" — under a schema that still says `int`,
/// which the evaluator reads boxed, through the reference arm, as it read a mistyped cell.
let private frameTable (rng: System.Random) (n: int) (mistype: bool) : Table =
    let rows = Array.init n (fun _ -> typedRow rng)

    if mistype && n > 0 then
        rows[rng.Next n][0] <- Str "mistyped"

    { Schema = typedSchema
      Columns =
        typedSchema
        |> List.mapi (fun ci field ->
            let cells = [ for r in rows -> r[ci] ]

            if ci = 0 && mistype && n > 0 then
                column
                    field.Name
                    StringType
                    (cells
                     |> List.map (fun c -> if c = Null then Null else Str(DataFrame.cellToken c)))
            else
                column field.Name field.Type cells) }

/// A right-hand table for the two-table verbs: the same schema, its own rows.
let private frameOther (rng: System.Random) : Table = frameTable rng (rng.Next 5) false

/// One drawn step, reaching every verb of the algebra.
let private genStep (rng: System.Random) : Transform =
    let name () =
        pick rng (typedSchema |> List.map (fun (f: Field) -> f.Name))

    let intCol () = pick rng (colsOfType IntType)

    match rng.Next 16 with
    | 0 -> Filter(genExpr rng 2)
    | 1 ->
        Derive(
            (if rng.Next 2 = 0 then
                 name ()
             else
                 "d" + string (rng.Next 3)),
            genExpr rng 2
        )
    | 2 -> Project([ for _ in 0 .. rng.Next 4 -> let n = name () in n, (if rng.Next 3 = 0 then n + "_p" else n) ])
    | 3 ->
        GroupBy(
            [ name () ],
            [ { Name = "agg"
                Fn = pick rng [ Sum; Count; Min; Max; Mean; First; CountDistinct ]
                Of = name ()
                Weight = None } ]
        )
    | 4 -> Sort([ for _ in 0 .. rng.Next 2 -> Slot.Lit(name ()), pick rng [ Asc; Desc ] ])
    | 5 -> Distinct
    | 6 -> Limit(Slot.Lit(rng.Next 6), Slot.Lit(rng.Next 3))
    | 7 ->
        Window
            { Fn =
                pick
                    rng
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
              Of = name ()
              PartitionBy = [ for _ in 0 .. rng.Next 2 -> name () ]
              OrderBy = [ name (), Asc ]
              As = (if rng.Next 3 = 0 then name () else "w") }
    | 8 ->
        Pivot
            { Index = [ name () ]
              On = name ()
              Values = intCol ()
              Agg = pick rng [ Sum; Count; Max ] }
    | 9 -> Unpivot([ name () ], [ for _ in 0 .. rng.Next 2 -> name () ])
    | 10 -> Join(Embedded(frameOther rng), [ name (), name () ], pick rng [ Inner; Left; Right; Outer; Semi; Anti ])
    | 11 -> Union(Embedded(frameOther rng))
    | 12 -> Intersect(Embedded(frameOther rng))
    | 13 -> Except(Embedded(frameOther rng))
    | _ -> Filter(Col(intCol ()) .> litInt (rng.Next 10 - 5))

let private genPipeline (rng: System.Random) : Transform list =
    [ for _ in 0 .. rng.Next 4 -> genStep rng ]

/// The generated sample: (table, pipeline) pairs. No table carries the mistyped column since Core
/// `1.0.0` (Phase 423): a pipeline that merged it with a typed one (`Union`, a join) produced a
/// column holding two unrelated types, which no `Table` can hold, so the reference had no answer.
/// The boundary law below still draws it — it round-trips without a pipeline.
let private frameSample (seed: int) (count: int) : (Table * Transform list) list =
    let rng = System.Random seed
    [ for _ in 1..count -> frameTable rng (rng.Next 7) false, genPipeline rng ]

[<Tests>]
let frameTests =
    testList
        "Frame"
        [ // Phase 326: the JavaScript host indexes the frame's arrays through `Raw` — unchecked only
          // where a loop proves the index, checked everywhere else with the .NET runtime's own
          // refusal. This pins the refusals a malformed frame meets on THIS host, and that the
          // shared messages are the runtime's; the node leg's parity probe holds the JavaScript host
          // to the same lines byte for byte (the Phase 326 results file).
          testCase "a malformed frame is refused alike on both hosts, with the runtime's messages"
          <| fun _ ->
              let message (f: unit -> unit) : string =
                  try
                      f ()
                      "answered"
                  with e ->
                      e.Message

              let indexMessage = message (fun () -> ([||]: int[])[0] |> ignore)

              let spanMessage =
                  message (fun () -> System.ReadOnlySpan<bool>([||], 0, 1).Length |> ignore)

              Expect.equal
                  (message (fun () -> Raw.outOfRange () |> ignore))
                  indexMessage
                  "the index refusal is the runtime's"

              Expect.equal
                  (message (fun () -> Raw.outOfSpan () |> ignore))
                  spanMessage
                  "the span refusal is the runtime's"

              let t =
                  tbl
                      [ Field.create "k" StringType
                        Field.create "v" IntType
                        Field.create "f" FloatType ]
                      [ column "k" StringType [ Str "a"; Str "b"; Str "a" ]
                        column "v" IntType [ Int 1; Int 2; Int 3 ]
                        column "f" FloatType [ Float 0.5; Float 1.5; Float 2.5 ] ]

              let good = Frame.ofTable t
              // A selection naming a row past the vectors; every vector a row short of the frame.
              let badSel = Frame.select good [| 0; 7; 1 |]

              let shortVecs =
                  { good with
                      Vecs = good.Vecs |> Array.map (fun v -> Vec.slice v 0 2) }

              Expect.isFalse (Frame.wellFormed badSel) "the selection is malformed"
              Expect.isFalse (Frame.wellFormed shortVecs) "the vectors are malformed"

              let step (frame: Frame) (s: Transform) () =
                  match DataFrame.evalStep DataFrame.noResolve Map.empty frame s with
                  | Ok f -> Frame.toTable f |> ignore
                  | Error e -> failwith (DataFrame.errorString e)

              let reading =
                  [ "derive", Derive("w", col "v" .+ litInt 1)
                    "sort", Transform.sortBy [ "v", Desc ]
                    "groupBy",
                    GroupBy(
                        [ "k" ],
                        [ { Name = "s"
                            Fn = Sum
                            Of = "v"
                            Weight = None } ]
                    )
                    "distinct", Distinct
                    "join", Join(Embedded t, [ "v", "v" ], Inner)
                    "window",
                    Window
                        { PartitionBy = [ "k" ]
                          OrderBy = [ "v", Asc ]
                          Fn = CumulSum
                          Of = "v"
                          As = "cs" }
                    "pivot",
                    Pivot
                        { Index = [ "k" ]
                          On = "v"
                          Values = "f"
                          Agg = Sum } ]

              Expect.equal
                  (message (fun () -> Frame.toTable badSel |> ignore))
                  indexMessage
                  "toTable over the selection"

              Expect.equal (message (step badSel (Transform.limit 2 0))) indexMessage "limit over the selection"

              for name, s in reading do
                  Expect.equal (message (step badSel s)) indexMessage (name + " over the selection")
                  Expect.equal (message (step shortVecs s)) indexMessage (name + " over the short vectors")

              // The filter kernel takes a span over the mask before its loop, so a short mask is
              // refused as a span is.
              Expect.equal
                  (message (step shortVecs (Filter(col "v" .> litInt 1))))
                  spanMessage
                  "filter over the short vectors"

              // Phase 333: a filter over a selection naming a row past the vectors is refused BY NAME,
              // on the comparison kernels' path (a typed comparison with a constant) and on the
              // compiled one alike. The kernels read the entry as an unset bit and DROPPED it: the
              // filter answered the two rows it could see. The message is plain concatenation, so
              // node prints the same line (the Phase 333 results file).
              for path, predicate in [ "kernel", col "v" .> litInt 0; "compiled", col "k" .>= litStr "a" ] do
                  match DataFrame.evalStep DataFrame.noResolve Map.empty badSel (Filter predicate) with
                  | Error e ->
                      Expect.equal
                          (DataFrame.errorString e)
                          "type error: the frame's selection names row 7, past its 3-row vectors"
                          (path + ": a filter over the selection is refused by name")
                  | Ok f ->
                      failtestf "%s: a filter over a selection past the vectors answered %A" path (Frame.toTable f)

          // Phase 326: the JavaScript host's slot table stands where `Dictionary` stands on .NET for
          // the token slots, the row hasher and the order codes. Held here to `Dictionary` over keys
          // whose hash collides on purpose (probing and growth both exercised), and to the caller's
          // numbering: slot `s` is the `s`-th new key met, whatever the hashes — the first-seen
          // order groups are emitted in.
          testCase "the open slot table holds what a Dictionary holds, numbered in first-seen order"
          <| fun _ ->
              let rng = System.Random 326
              let table = DataFrame.OpenSlots<int>((fun k -> k % 7), (fun a b -> a = b))
              let reference = System.Collections.Generic.Dictionary<int, int>()
              let met = ResizeArray<int>()

              for step in 1..5000 do
                  // D64: a reservation mid-run rehashes what the table holds and changes no slot.
                  if step = 700 then
                      table.Reserve 3000

                  let k = rng.Next(-2000, 2000)
                  let found = table.Find k

                  match reference.TryGetValue k with
                  | true, s -> Expect.equal found s "a held key finds its slot"
                  | _ ->
                      Expect.equal found -1 "an absent key finds nothing"
                      let s = reference.Count
                      reference[k] <- s
                      table.Add(k, s)
                      met.Add k

              Expect.equal table.Count reference.Count "as many keys as the dictionary"

              for s in 0 .. met.Count - 1 do
                  Expect.equal (table.Find met[s]) s "slot s is the s-th key met"

              // Rows of cells under the token relation, as the JavaScript `CellKey.slots` keys them.
              let rows =
                  DataFrame.OpenSlots<Cell[]>(
                      (fun cells -> DataFrame.CellKey.row.GetHashCode cells),
                      (fun a b -> DataFrame.CellKey.row.Equals(a, b))
                  )

              let keys =
                  [ [| Int 1; Str "a" |]
                    [| Float 1.0; Str "a" |]
                    [| Float -0.0; Null |]
                    [| Float nan; Null |] ]

              keys |> List.iteri (fun s k -> rows.Add(k, s))
              Expect.equal (rows.Find [| Int 1; Str "a" |]) 0 "an int key is its own"
              Expect.equal (rows.Find [| Float 1.0; Str "a" |]) 1 "a float key is not the int's"
              Expect.equal (rows.Find [| Float 0.0; Null |]) 2 "-0.0 and 0.0 are one token"
              Expect.equal (rows.Find [| Float nan; Null |]) 3 "every NaN is one token"
              Expect.equal (rows.Find [| Int 2; Str "a" |]) -1 "an unmet row finds nothing"

          testCase "every step of every generated pipeline leaves the frame well-formed, and the fold is the reference"
          <| fun _ ->
              // Every vector the frame's row count, every selection entry inside it — after each
              // step, whichever family the step belongs to, over frames a `Filter` emptied, a
              // `Sort` permuted and a `Derive` widened as much as over fresh ones.
              let mutable steps = 0
              let mutable emptied = 0

              for table, pipeline in frameSample 267 400 do
                  let mutable frame = Frame.ofTable table
                  Expect.isTrue (Frame.wellFormed frame) "the unpacked table is well-formed"
                  let mutable failed = false

                  for step in pipeline do
                      if not failed then
                          match DataFrame.evalStep DataFrame.noResolve Map.empty frame step with
                          | Ok next ->
                              steps <- steps + 1

                              if Frame.rows next = 0 then
                                  emptied <- emptied + 1

                              Expect.isTrue (Frame.wellFormed next) (sprintf "well-formed after %A" step)
                              frame <- next
                          | Error _ -> failed <- true

                  if not failed then
                      let folded =
                          try
                              Ok(Frame.toTable frame)
                          with e ->
                              failtestf "the fold of %A over %A cannot leave the frame: %s" pipeline table e.Message

                      Expect.equal
                          (tokenised folded)
                          (tokenised (DataFrame.evalPipeline pipeline table))
                          "the stepwise fold, packed back, is the reference answer"

              // Adequacy: the sample reached the invariant often, and on emptied frames.
              Expect.isGreaterThan steps 200 "the sample took steps"
              Expect.isGreaterThan emptied 10 "the sample reached emptied frames"

          testCase
              "a source prepared once answers every pipeline as the reference does, and answering does not consume it"
          <| fun _ ->
              // The one new public surface: `prepare` pays the boundary, `evalPrepared` evaluates
              // over it. Three pipelines in turn over ONE prepared source, the first of them
              // twice, so a verb that wrote into a shared vector — a `Derive` upserting in place, a
              // `Sort` permuting — would be caught by the second answer disagreeing with the first.
              let rng = System.Random 2670

              for _ in 1..120 do
                  let table = frameTable rng (rng.Next 7) false
                  let prepared = DataFrame.prepare table
                  let pipelines = [ genPipeline rng; genPipeline rng; genPipeline rng ]

                  let answers =
                      [ for p in pipelines @ [ List.head pipelines ] ->
                            p, DataFrame.evalPrepared DataFrame.noResolve Map.empty p prepared ]

                  for p, answer in answers do
                      Expect.equal
                          (tokenised answer)
                          (tokenised (DataFrame.evalPipelineWithInEnv DataFrame.noResolve Map.empty p table))
                          "evalPrepared = the reference"

                  Expect.equal
                      (tokenised (snd (List.last answers)))
                      (tokenised (snd (List.head answers)))
                      "the first pipeline answers the same twice"

          testCase
              "the boundary pads a short column and an absent one with Null and cuts a long one, as the row form did"
          <| fun _ ->
              // `Column.cell` was total and answered `Null` past the end; the frame's unpack is the
              // same rule paid once per column.
              let t: Table =
                  { Schema =
                      [ Field.create "a" IntType
                        Field.create "b" IntType
                        Field.create "c" StringType ]
                    Columns =
                      [ column "a" IntType [ Int 1; Int 2; Int 3 ]
                        column "b" IntType [ Int 9 ]
                        column "zzz" IntType [ Int 4; Int 5; Int 6; Int 7 ] ] }

              let expected: Table =
                  { Schema = t.Schema
                    Columns =
                      [ column "a" IntType [ Int 1; Int 2; Int 3 ]
                        column "b" IntType [ Int 9; Null; Null ]
                        column "c" StringType [ Null; Null; Null ] ] }

              Expect.equal (Frame.toTable (Frame.ofTable t)) expected "padded, cut and absent-as-null"
              Expect.equal (DataFrame.evalPipeline [] t) (Ok expected) "and the empty pipeline says the same"

          // ---- Phase 423: the boundary is a view over the column's vectors, in and out ----

          testCase
              "the boundary in borrows a fitting column's storage and the boundary out adopts the frame's: no copy either way"
          <| fun _ ->
              // `Frame.ofTable` hands the kernels the column's own backing arrays (Phase 418's borrow,
              // under the no-write rule); `Frame.toTable` hands Core the frame's arrays as the column's
              // vectors. Both are reference facts, so both are asserted by reference.
              let ints = Vector.adopt [| 1; 2; 3 |]
              let floats = Vector.adopt [| 1.5; 2.5; 3.5 |]
              let mask = Vector.adopt [| true; false; true |]
              let strs = Vector.adopt [| "a"; "b"; "c" |]

              let t: Table =
                  { Schema =
                      [ Field.create "i" IntType
                        Field.create "f" FloatType
                        Field.create "s" StringType ]
                    Columns =
                      [ Column.ofInts "i" ints AllValid
                        Column.ofFloats "f" floats (Validity.Mask mask)
                        Column.ofStrs "s" strs AllValid ] }

              let f = Frame.ofTable t

              match f.Vecs with
              | [| Ints(a, _); Floats(b, m); Strs(StringType, c, _) |] ->
                  Expect.isTrue
                      (obj.ReferenceEquals(a, (Vector.Unsafe.borrow ints).Array))
                      "the int storage is borrowed"

                  Expect.isTrue
                      (obj.ReferenceEquals(b, (Vector.Unsafe.borrow floats).Array))
                      "the float storage is borrowed"

                  Expect.isTrue
                      (obj.ReferenceEquals(c, (Vector.Unsafe.borrow strs).Array))
                      "the string storage is borrowed"
#if !FABLE_COMPILER
                  Expect.isTrue
                      (obj.ReferenceEquals(m, (Vector.Unsafe.borrow mask).Array))
                      "the mask is borrowed on .NET"
#endif
              | other -> failtestf "three typed vectors expected, got %A" other

              let out = Frame.toTable f

              match out.Columns |> List.map (fun c -> c.Data) with
              | [ ColumnData.Ints(a, _); ColumnData.Floats(b, _); ColumnData.Strs(c, _) ] ->
                  Expect.isTrue
                      (obj.ReferenceEquals((Vector.Unsafe.borrow a).Array, (Vector.Unsafe.borrow ints).Array))
                      "the int storage is handed back"

                  Expect.isTrue
                      (obj.ReferenceEquals((Vector.Unsafe.borrow b).Array, (Vector.Unsafe.borrow floats).Array))
                      "the float storage is handed back"

                  Expect.isTrue
                      (obj.ReferenceEquals((Vector.Unsafe.borrow c).Array, (Vector.Unsafe.borrow strs).Array))
                      "the string storage is handed back"
              | other -> failtestf "three typed columns expected, got %A" other

              Expect.equal out t "the round trip is the table"

              // A slice is a view into a longer array: the frame cannot index it from zero, so it is
              // the one typed column that is copied — and the copy is exactly the slice.
              let sliced = Column.ofInts "i" (Vector.slice 1 2 ints) AllValid

              let g =
                  Frame.ofTable
                      { Schema = [ Field.create "i" IntType ]
                        Columns = [ sliced ] }

              match g.Vecs with
              | [| Ints(a, _) |] -> Expect.equal a [| 2; 3 |] "the slice's own elements"
              | other -> failtestf "one int vector expected, got %A" other

              // A column of another type than its schema entry is read boxed, as its cells.
              let h =
                  Frame.ofTable
                      { Schema = [ Field.create "i" IntType ]
                        Columns = [ Column.ofStrs "i" strs AllValid ] }

              match h.Vecs with
              | [| Cells cells |] -> Expect.equal cells [| Str "a"; Str "b"; Str "c" |] "the disagreeing column's cells"
              | other -> failtestf "one boxed vector expected, got %A" other

          testCase
              "the boundary laws hold over every column type and a ragged column: Table in, Table out and the round trip"
          <| fun _ ->
              // Table in: every column unpacks to the padded (or cut) cells, typed exactly where the
              // column is of its declared type and the table's length (and then its storage is the
              // column's own), boxed where it disagrees with its schema entry. Table out: a frame's
              // table, read back through the vectors, is the padded table, through a selection too.
              // Round trip: `toTable (ofTable t)` is the padded table. The sample is guarded: every
              // column type unpacks typed, and ragged and boxed columns both occur.
              let rng = System.Random 3271
              let mutable typed = Set.empty
              let mutable ragged = 0
              let mutable boxed = 0
              let mutable borrowed = 0

              for i in 1..300 do
                  let n = rng.Next 7
                  let t = frameTable rng n (i % 3 = 0)

                  // Every fourth table has one column cut short, and every fifth one column too long.
                  let t =
                      if n > 0 && (i % 4 = 0 || i % 5 = 0) then
                          let k = rng.Next t.Columns.Length

                          { t with
                              Columns =
                                  t.Columns
                                  |> List.mapi (fun ci c ->
                                      if ci <> k then
                                          c
                                      elif i % 4 = 0 then
                                          KitColumn.create c.Name c.Type (List.truncate (n - 1) (Column.toCells c))
                                      else
                                          KitColumn.create
                                              c.Name
                                              c.Type
                                              ((Column.toCells c) @ [ List.head (Column.toCells c) ])) }
                      else
                          t

                  let n = Table.rowCount t
                  let frame = Frame.ofTable t
                  Expect.isTrue (Frame.wellFormed frame) "the unpacked table is well-formed"

                  let paddedCells (name: string) : Cell list =
                      let cells =
                          match Table.tryColumn name t with
                          | Some c -> (Column.toCells c)
                          | None -> []

                      [ for p in 0 .. n - 1 -> List.tryItem p cells |> Option.defaultValue Null ]

                  t.Schema
                  |> List.iteri (fun ci field ->
                      let name = field.Name
                      let ty = field.Type
                      let expected = paddedCells name
                      let v = frame.Vecs[ci]

                      Expect.equal
                          [ for p in 0 .. n - 1 -> DataFrame.cellToken (Vec.cellAt v p) ]
                          (expected |> List.map DataFrame.cellToken)
                          "Table in: the padded cells"

                      // A column of the schema's type fits; so does an all-null column of another
                      // type (Phase 423) — there is no cell to disagree, and the frame types it by
                      // the schema entry.
                      let fits =
                          match Table.tryColumn name t with
                          | Some c -> c.Type = ty || Column.toCells c |> List.forall ((=) Null)
                          | None -> true

                      Expect.equal
                          (Vec.declaredType v)
                          (if fits then Some ty else None)
                          "Table in: typed exactly where it fits"

                      if fits then
                          typed <- Set.add (ColumnType.tag ty) typed
                      else
                          boxed <- boxed + 1

                      match Table.tryColumn name t with
                      | Some c when Column.length c = n && c.Type = ty ->
                          let shared =
                              match v, c.Data with
                              | Ints(a, _), ColumnData.Ints(cv, _) ->
                                  obj.ReferenceEquals(a, (Vector.Unsafe.borrow cv).Array)
                              | Floats(a, _), ColumnData.Floats(cv, _) ->
                                  obj.ReferenceEquals(a, (Vector.Unsafe.borrow cv).Array)
                              | Strs(_, a, _), ColumnData.Strs(cv, _) ->
                                  obj.ReferenceEquals(a, (Vector.Unsafe.borrow cv).Array)
                              // A bool, a decimal and a temporal column take another form in the frame.
                              | _ -> true

                          Expect.isTrue shared "Table in: a column of the table's length is a view over its storage"
                          borrowed <- borrowed + 1
                      | Some c when Column.length c <> n -> ragged <- ragged + 1
                      | _ -> ())

                  // The padded table: each column under its OWN type (a column that disagrees with
                  // its schema entry comes back disagreeing the same way, Phase 423), an absent
                  // column under the schema's.
                  let padded: Table =
                      { Schema = t.Schema
                        Columns =
                          t.Schema
                          |> List.map (fun f ->
                              // ... where it has a present cell to disagree with; an all-null or
                              // empty column is typed by the schema entry on the way back.
                              let ty =
                                  match Table.tryColumn f.Name t with
                                  | Some c when Column.toCells c |> List.exists ((<>) Null) -> c.Type
                                  | _ -> f.Type

                              KitColumn.create f.Name ty (paddedCells f.Name)) }

                  Expect.equal (tokenised (Ok(Frame.toTable frame))) (tokenised (Ok padded)) "round trip"

                  let reversed = Frame.select frame (Array.init n (fun p -> n - 1 - p))

                  let paddedReversed =
                      { padded with
                          Columns =
                              padded.Columns
                              |> List.map (fun c -> KitColumn.create c.Name c.Type (List.rev (Column.toCells c))) }

                  Expect.equal
                      (tokenised (Ok(Frame.toTable reversed)))
                      (tokenised (Ok paddedReversed))
                      "Table out through a selection"

              Expect.equal typed (allTypes |> List.map ColumnType.tag |> Set.ofList) "every column type unpacks typed"

              Expect.isGreaterThan ragged 50 "the sample reached ragged columns"
              Expect.isGreaterThan boxed 50 "the sample reached boxed columns"
              Expect.isGreaterThan borrowed 500 "the sample borrowed storage"

          testCase
              "the typed path types a derived column from its cells: all null is String, an upsert replaces in place, a window appends a fresh name"
          <| fun _ ->
              let t: Table =
                  { Schema = [ Field.create "i" IntType; Field.create "j" IntType ]
                    Columns = [ column "i" IntType [ Int 1; Int 2 ]; column "j" IntType [ Null; Null ] ] }

              let schemaOf (pipeline: Transform list) =
                  match DataFrame.evalPipeline pipeline t with
                  | Ok out -> out.Schema
                  | Error e -> failtestf "unexpected error %A" e

              Expect.equal
                  (schemaOf [ Derive("d", col "i" .+ col "j") ])
                  [ Field.create "i" IntType; Field.create "j" IntType; Field.create "d" IntType ]
                  "an integer kernel that answers null on every row is still an int column (Phase 338)"

              Expect.equal
                  (schemaOf [ Derive("d", col "i" .+ litInt 1) ])
                  [ Field.create "i" IntType; Field.create "j" IntType; Field.create "d" IntType ]
                  "one present cell and it is Int"

              Expect.equal
                  (schemaOf [ Derive("i", cast FloatType (col "i")) ])
                  [ Field.create "i" FloatType; Field.create "j" IntType ]
                  "a Derive over an existing name replaces it in place"

              Expect.equal
                  (schemaOf
                      [ Window
                            { Fn = RowNumber
                              Of = "i"
                              PartitionBy = []
                              OrderBy = [ "i", Asc ]
                              As = "rn" } ])
                  [ Field.create "i" IntType
                    Field.create "j" IntType
                    Field.create "rn" IntType ]
                  "a Window appends its column"

              // Phase 450 (D28): a Window never upserts; an existing name is refused instead.
              Expect.isError
                  (DataFrame.evalPipeline
                      [ Window
                            { Fn = RowNumber
                              Of = "i"
                              PartitionBy = []
                              OrderBy = [ "i", Asc ]
                              As = "i" } ]
                      t)
                  "a Window onto an existing name is refused, not appended" ]

// ---------------------------------------------------------------------------
//  Phase 270 — the kernel pair. The evaluator runs its row-local verbs through
//  a kernel set chosen when the package is compiled: the portable member under
//  Fable, the native member (vector compares, the thread pool) on .NET. The
//  portable member compiles on .NET too, so both run here, on one host, and
//  are held equal — kernel by kernel, over the transform law vectors, over the
//  generated sample, and over frames many morsels long.
// ---------------------------------------------------------------------------

/// A pipeline evaluated through one member of the kernel pair: the public driver's own fold over a
/// prepared source, with that member in place of the host's.
let private evalWith
    (k: KernelSet)
    (env: Map<string, Cell>)
    (pipeline: Transform list)
    (t: Table)
    : Result<Table, EvalError> =
    DataFrame.evalPreparedCountedWith k DataFrame.noResolve env pipeline (DataFrame.prepare t)
    |> Result.map fst

/// An answer as the bytes the parity contract compares: the canonical wire string of a table, and
/// the refusal's text — the pair must refuse with the SAME error, the first one in row order.
let private wireOf (r: Result<Table, EvalError>) : string =
    match r with
    | Ok t -> "ok " + ColumnCodec.encode (Embedded t)
    | Error e -> "error " + DataFrame.errorString e

let private allCmpOps = [ CLt; CLe; CGt; CGe; CEq; CNe ]

/// The per-row definition every comparison kernel answers: present, and the pinned ordering holds.
let private cmpDefinition (op: CmpOp) (count: int) (present: int -> bool) (cmp: int -> int) : bool[] =
    Array.init count (fun p -> present p && Kernels.holds op (cmp p))

/// A bitmap read back one row at a time, with every bit past `count` required clear.
let private bitsOf (bits: uint32[]) (count: int) : bool[] =
    Expect.equal bits.Length (Kernels.words count) "one word per 32 rows"

    for p in count .. bits.Length * 32 - 1 do
        Expect.isFalse (Kernels.isSet bits p) (sprintf "bit %d past the %d rows is clear" p count)

    Array.init count (Kernels.isSet bits)

/// A predicate the comparison kernels answer: `And` / `Or` over comparisons of a typed numeric
/// column with a constant — a literal or a bound param — on either side.
let rec private kernelPred (rng: System.Random) (depth: int) : ColExpr =
    if depth <= 0 || rng.Next 3 = 0 then
        let column, constant =
            match rng.Next 5 with
            | 0 -> pick rng (colsOfType IntType), Lit(conformingCell rng IntType)
            | 1 -> pick rng (colsOfType IntType), param "p"
            | 2 -> pick rng (colsOfType FloatType), Lit(conformingCell rng FloatType)
            | 3 -> pick rng (colsOfType FloatType), param "pf"
            | _ -> pick rng (colsOfType FloatType), litInt (rng.Next(-5, 6))

        let op = pick rng [ Lt; Le; Gt; Ge; Eq; Ne ]

        if rng.Next 2 = 0 then
            Binary(op, col column, constant)
        else
            Binary(op, constant, col column)
    else
        Binary(pick rng [ And; Or ], kernelPred rng (depth - 1), kernelPred rng (depth - 1))

/// A table over `typedSchema` whose every cell conforms to its column or is null, so every column
/// unpacks TYPED and the kernels are reachable.
let private conformingTable (rng: System.Random) (n: int) : Table =
    { Schema = typedSchema
      Columns =
        typedSchema
        |> List.map (fun f ->
            column f.Name f.Type [ for _ in 1..n -> if rng.Next 8 = 0 then Null else conformingCell rng f.Type ]) }

/// The float aggregates a reassociated reduction would change the last bit of.
let private floatAggs (over: string) : Agg list =
    [ { Name = "sum"
        Fn = Sum
        Of = over
        Weight = None }
      { Name = "mean"
        Fn = Mean
        Of = over
        Weight = None }
      { Name = "sd"
        Fn = StdDev
        Of = over
        Weight = None } ]

/// A member of a JSON object, for reading the law vector file.
let private jsonMember (name: string) (el: JVal) : JVal option =
    match el with
    | JObj ms -> ms |> List.tryPick (fun (k, v) -> if k = name then Some v else None)
    | _ -> None

/// A string member of a JSON object.
let private jsonText (name: string) (el: JVal) : string option =
    match jsonMember name el with
    | Some(JStr s) -> Some s
    | _ -> None

/// Phase 342 — an evaluation whose result stays prepared: `DataFrame.evalToPrepared` held to
/// `evalPrepared` and to the chain through the `Table` boundary.
[<Tests>]
let preparedResultTests =
    testList
        "an evaluation kept prepared (Phase 342)"
        [ testCase
              "an evaluation kept prepared answers evalPrepared's table and errors over the transform vectors' sample, and serves as the next pipeline's source (the law the node harness runs too)"
          <| fun _ ->
              let failures, compared = PreparedResultLaw.check ()
              Expect.isEmpty failures (sprintf "the prepared-result law: %A" (List.truncate 5 failures))
              let n = TransformVectorSample.iterations
              // Every vector, then every vector's kept result fed every pipeline twice over.
              Expect.isGreaterThan compared (n * 10) "the law compared the sample, not a handful"

          testCase
              "over the committed transform law vectors, toTable of the kept result is the vector's answer and a refusal is evalPrepared's refusal"
          <| fun _ ->
              let path =
                  System.IO.Path.Combine(OwnedConformance.root (), "laws", "transform-laws.json")

              let doc =
                  match Json.parse (System.IO.File.ReadAllText path) with
                  | Ok d -> d
                  | Error m -> failtestf "the vector file did not parse: %s" m

              let vectors =
                  match jsonMember "vectors" doc with
                  | Some(JArr items) -> items |> List.filter (fun v -> jsonText "case" v = Some "evalPipeline")
                  | _ -> failtest "the vector file carries no vectors"

              Expect.equal vectors.Length TransformVectorSample.iterations "one evalPipeline vector per iteration"
              let mutable refused = 0

              for v in vectors do
                  let id = jsonText "id" v |> Option.defaultValue "?"
                  let input = jsonMember "input" v |> Option.get
                  let expected = jsonMember "expected" v |> Option.get

                  let pipeline =
                      match DataFrameCodec.decodePipeline (jsonText "pipeline" input |> Option.get) with
                      | Ok p -> p
                      | Error e -> failtestf "%s: the pipeline did not decode (%s)" id (ColumnCodec.errorString e)

                  let source =
                      match ColumnCodec.decode (jsonText "source" input |> Option.get) with
                      | Ok(Embedded t) -> DataFrame.prepare t
                      | other -> failtestf "%s: the source is not an embedded table (%A)" id other

                  let reference = DataFrame.evalPrepared DataFrame.noResolve Map.empty pipeline source
                  let kept = DataFrame.evalToPrepared DataFrame.noResolve Map.empty pipeline source

                  match jsonText "verdict" expected, reference, kept with
                  | Some "ok", Ok r, Ok p ->
                      let kept = ColumnCodec.encode (Embedded(DataFrame.toTable p))

                      // Within this host the law is byte-exact: the kept result IS evalPrepared's.
                      Expect.equal
                          kept
                          (ColumnCodec.encode (Embedded r))
                          (sprintf "%s: toTable of the kept result is evalPrepared's answer, byte for byte" id)

                      // Against the vector, as a certifying host compares (Phase 559, D44): the file was
                      // emitted on one host, so its host-rounded columns hold within their tolerance.
                      match
                          VectorTolerance.tableAgrees
                              (VectorTolerance.ofExpected expected)
                              (jsonText "table" expected |> Option.get)
                              kept
                      with
                      | None -> ()
                      | Some why -> failtestf "%s: toTable of the kept result is not the vector's answer: %s" id why
                  | Some "error", Error a, Error b ->
                      refused <- refused + 1
                      Expect.equal b a (sprintf "%s: the kept evaluation refuses with evalPrepared's error" id)
                  | verdict, r, k ->
                      failtestf "%s: the vector says %A; evalPrepared %A; evalToPrepared %A" id verdict r k

              Expect.isGreaterThan refused 0 "the sample carries refusals, so the error clause was exercised"

          testCase
              "a chain of three pipelines kept prepared between hops answers what the chain through the Table boundary answers, and a kept result takes column ops as a prepared table does"
          <| fun _ ->
              let rng = System.Random 3420

              let ev p src =
                  DataFrame.evalPrepared DataFrame.noResolve typedEnv p src

              let keep p src =
                  DataFrame.evalToPrepared DataFrame.noResolve typedEnv p src

              let mutable chains = 0
              let mutable selected = 0

              for _ in 1..300 do
                  let table = frameTable rng (rng.Next 9) false
                  let p1, p2, p3 = genPipeline rng, genPipeline rng, genPipeline rng

                  // Through the boundary at every hop: Table out, Table in.
                  let viaTables =
                      DataFrame.evalPipelineWithInEnv DataFrame.noResolve typedEnv p1 table
                      |> Result.bind (DataFrame.evalPipelineWithInEnv DataFrame.noResolve typedEnv p2)
                      |> Result.bind (DataFrame.evalPipelineWithInEnv DataFrame.noResolve typedEnv p3)

                  // Kept prepared between hops: the boundary once in, once out.
                  let viaPrepared =
                      keep p1 (DataFrame.prepare table)
                      |> Result.bind (keep p2)
                      |> Result.bind (ev p3)

                  Expect.equal (tokenised viaPrepared) (tokenised viaTables) (sprintf "%A > %A > %A" p1 p2 p3)
                  chains <- chains + 1

                  match keep p1 (DataFrame.prepare table) with
                  | Ok kept ->
                      if
                          p1
                          |> List.exists (function
                              | Filter _
                              | Sort _
                              | Limit _ -> true
                              | _ -> false)
                      then
                          selected <- selected + 1

                      let back = DataFrame.toTable kept
                      Expect.isTrue (obj.ReferenceEquals(back, DataFrame.toTable kept)) "the table is built once"

                      match back.Schema with
                      | field :: _ when Table.rowCount back > 0 ->
                          let op = SetCell(field.Name, 0, Null)

                          // Compared as wire: the generated cells carry NaN, which no structural
                          // equality holds equal to itself.
                          let wire (p: Prepared) =
                              ColumnCodec.encode (Embedded(DataFrame.toTable p))

                          Expect.equal
                              (ColumnOps.applyPrepared op kept |> Result.map wire)
                              (ColumnOps.applyPrepared op (DataFrame.prepare back) |> Result.map wire)
                              "a column op over the kept result is the op over its table prepared"
                      | _ -> ()
                  | Error _ -> ()

              Expect.equal chains 300 "every chain compared"
              Expect.isGreaterThan selected 30 "kept results whose last steps left a selection were reached"

          testCase "a kept result over no columns stands for the empty table, as its table prepared afresh does"
          <| fun _ ->
              let t: Table =
                  { Schema = [ Field.create "a" IntType ]
                    Columns = [ column "a" IntType [ Int 1; Int 2; Int 3 ] ] }

              let none = [ Project [] ]
              let follow = [ Derive("x", litInt 1) ]

              match DataFrame.evalToPrepared DataFrame.noResolve Map.empty none (DataFrame.prepare t) with
              | Ok kept ->
                  let back = DataFrame.toTable kept

                  Expect.equal
                      (tokenised (DataFrame.evalPrepared DataFrame.noResolve Map.empty follow kept))
                      (tokenised (DataFrame.evalPipeline follow back))
                      "a follow-on over the kept result answers as over its table"
              | Error e ->
                  Expect.isTrue (Result.isError (DataFrame.evalPipeline none t)) (sprintf "refused alike: %A" e) ]

// ---- Phase 415: the source seam ----

/// A table's rows read BY POSITION — column `c` of the table is cell `c` of every row — the way a
/// host reads a statement's rows or a cached result out, with no column looked up by name.
let private rowsByPosition (t: Table) : Cell[] list =
    let columns = t.Columns |> List.map (Column.toCells >> List.toArray) |> List.toArray
    let n = if columns.Length = 0 then 0 else columns[0].Length
    [ for i in 0 .. n - 1 -> columns |> Array.map (fun c -> c[i]) ]

/// A prefix's result handed through the seam: out as a schema and rows, in through `prepareRows`.
let private handOff (p: Prepared) : Result<Prepared, EvalError> =
    let t = DataFrame.toTable p
    DataFrame.prepareRows t.Schema (rowsByPosition t)

/// The pipeline split after `k` steps: the prefix evaluated, its result handed through the seam,
/// the remainder evaluated over it. A pipeline's functions are defined for the whole pipeline (Phase
/// 596, `DECISIONS.md` D48), so each half carries every `Define` step, wherever it stood.
let private evalSplitIn
    (env: Map<string, Cell>)
    (k: int)
    (pipeline: Transform list)
    (source: Prepared)
    : Result<Table, EvalError> =
    let isDefine =
        function
        | Define _ -> true
        | _ -> false

    let defs = pipeline |> List.filter isDefine

    let half (steps: Transform list) =
        defs @ (steps |> List.filter (isDefine >> not))

    DataFrame.evalToPrepared DataFrame.noResolve env (half (List.take k pipeline)) source
    |> Result.bind handOff
    |> Result.bind (DataFrame.evalPrepared DataFrame.noResolve env (half (List.skip k pipeline)))

let private evalSplit = evalSplitIn Map.empty

/// The law over `pairs`: every split of every pipeline answers what the whole pipeline answers,
/// refusals included. Answers how many splits it compared, how many fell strictly inside a
/// pipeline, and how many whole pipelines refused, so a caller can tell a pass from a vacuous one.
let private splitLaw (env: Map<string, Cell>) (pairs: (Table * Transform list) list) : int * int * int =
    let mutable splits = 0
    let mutable inner = 0
    let mutable refused = 0

    for i, (table, pipeline) in List.indexed pairs do
        let source = DataFrame.prepare table
        let whole = DataFrame.evalPrepared DataFrame.noResolve env pipeline source

        if Result.isError whole then
            refused <- refused + 1

        for k in 0 .. List.length pipeline do
            Expect.equal
                (tokenised (evalSplitIn env k pipeline source))
                (tokenised whole)
                (sprintf "pair %d split after %d of %A" i k pipeline)

            splits <- splits + 1

            if k > 0 && k < List.length pipeline then
                inner <- inner + 1

    splits, inner, refused

[<Tests>]
let sourceSeamTests =
    testList
        "The source seam (Phase 415)"
        [ testCase
              "a pipeline split at any step through the seam answers what the whole pipeline answers, over the transform vectors and the generated sample"
          <| fun _ ->
              let splits, inner, refused = splitLaw Map.empty (PreparedResultLaw.sample ())
              Expect.isGreaterThan inner 0 "the vectors carry pipelines split strictly inside"
              Expect.isGreaterThan refused 0 "the vectors carry refusals, so the error clause was exercised"
              Expect.isGreaterThan splits inner "the empty prefix and the empty remainder were compared too"

              // The vectors' pipelines are short; the generated sample chains two drawn pipelines,
              // under a param env, so most splits fall inside one.
              let rng = System.Random 4150

              let pairs =
                  [ for _ in 1..400 -> frameTable rng (rng.Next 9) false, genPipeline rng @ genPipeline rng ]

              let splits, inner, refused = splitLaw typedEnv pairs
              Expect.isGreaterThan inner 500 "splits strictly inside a generated pipeline were reached"
              Expect.isGreaterThan refused 0 "generated refusals were compared"
              Expect.isGreaterThan splits inner "the empty prefix and the empty remainder were compared too"

          testCase "a split after a join that renames two colliding columns hands both through under their own names"
          <| fun _ ->
              // Phase 411's shape: the left already carries `x_right`, so the right's `x` is named
              // `x_right_2`. The remainder reads both by name after the hand-off.
              let left =
                  tbl
                      [ Field.create "k" IntType
                        Field.create "x" IntType
                        Field.create "x_right" IntType ]
                      [ column "k" IntType [ Int 1; Int 2; Int 3 ]
                        column "x" IntType [ Int 10; Int 20; Int 30 ]
                        column "x_right" IntType [ Int 100; Int 200; Int 300 ] ]

              let right =
                  tbl
                      [ Field.create "kk" IntType; Field.create "x" IntType ]
                      [ column "kk" IntType [ Int 1; Int 3 ]; column "x" IntType [ Int 7; Int 9 ] ]

              let pipeline =
                  [ Join(Embedded right, [ "k", "kk" ], Left)
                    Project [ "k", "k"; "x_right", "lx"; "x_right_2", "rx" ]
                    Filter(not' (isNull' (col "rx"))) ]

              let source = DataFrame.prepare left

              let whole =
                  DataFrame.evalPrepared DataFrame.noResolve Map.empty pipeline source |> okTable

              Expect.equal (cellsOf "lx" whole) [ Int 100; Int 300 ] "the left's x_right"
              Expect.equal (cellsOf "rx" whole) [ Int 7; Int 9 ] "the right's x"

              for k in 0..3 do
                  Expect.equal
                      (tokenised (evalSplit k pipeline source))
                      (tokenised (Ok whole))
                      (sprintf "split after %d" k)

          testCase "a window output naming an existing column refuses at every split, as the whole pipeline does"
          <| fun _ ->
              // Phase 450 (D28): before it, this window appended a second `v`, which re-entered
              // through the `Table` door as the first one (D25). Now the whole pipeline refuses, and
              // so does every split of it, the window in the prefix or in the remainder.
              let t =
                  tbl
                      [ Field.create "g" StringType; Field.create "v" IntType ]
                      [ column "g" StringType [ Str "a"; Str "a"; Str "b" ]
                        column "v" IntType [ Int 5; Int 6; Int 7 ] ]

              let source = DataFrame.prepare t

              for fn in [ RowNumber; CumulMax ] do
                  let pipeline =
                      [ Derive("w", col "v")
                        Window
                            { PartitionBy = [ "g" ]
                              OrderBy = [ "v", Asc ]
                              Fn = fn
                              Of = "v"
                              As = "v" }
                        Derive("x", col "v") ]

                  let whole = DataFrame.evalPrepared DataFrame.noResolve Map.empty pipeline source

                  match whole with
                  | Error(TypeError detail) ->
                      Expect.stringContains detail "window output 'v'" "the whole pipeline names the column"
                  | other -> failtestf "%A: the whole pipeline must refuse the colliding output, got %A" fn other

                  for k in 0..3 do
                      Expect.equal
                          (tokenised (evalSplit k pipeline source))
                          (tokenised whole)
                          (sprintf "%A split after %d" fn k)

          testCase "a schema naming a column twice is carried by position through the seam"
          <| fun _ ->
              // No verb produces such a schema now (D20, D28), but a host's reader may hand one in,
              // and the seam reads by position: each `v` keeps its own cells.
              let schema = [ Field.create "v" IntType; Field.create "v" IntType ]

              match DataFrame.prepareRows schema [ [| Int 1; Int 10 |]; [| Int 2; Int 20 |] ] with
              | Ok p ->
                  let t = DataFrame.toTable p
                  Expect.equal (t.Columns |> List.map _.Name) [ "v"; "v" ] "both columns are kept"
                  Expect.equal (Column.toCells t.Columns[0]) [ Int 1; Int 2 ] "the first v is the first cell"
                  Expect.equal (Column.toCells t.Columns[1]) [ Int 10; Int 20 ] "the second v is the second cell"
              | Error e -> failtestf "a repeated-name schema was refused: %s" (DataFrame.errorString e)

          testCase
              "rows read in through the seam answer as the table they came from, and a row of the wrong width is refused by its index"
          <| fun _ ->
              let viaRows = DataFrame.prepareRows people.Schema (rowsByPosition people)

              let pipeline =
                  [ Filter(col "salary" .> litInt 95); Derive("pay", col "salary" .+ litInt 1) ]

              Expect.equal
                  (tokenised (
                      viaRows
                      |> Result.bind (DataFrame.evalPrepared DataFrame.noResolve Map.empty pipeline)
                  ))
                  (tokenised (run pipeline))
                  "the seam's source answers as the table's"

              Expect.equal
                  (tokenised (viaRows |> Result.map DataFrame.toTable))
                  (tokenised (Ok people))
                  "the source the rows make stands for the table they came from"

              let schema = [ Field.create "a" IntType; Field.create "b" IntType ]

              match DataFrame.prepareRows schema [ [| Int 1; Int 2 |]; [| Int 3 |]; [| Int 4; Int 5; Int 6 |] ] with
              | Error(TypeError detail) ->
                  Expect.equal detail "source row 1: 1 cells, schema width 2" "the first ragged row is named"
              | other -> failtestf "a ragged row was not refused: %A" other

              match DataFrame.prepareRows schema [] with
              | Ok p -> Expect.equal (Table.rowCount (DataFrame.toTable p)) 0 "no rows is the empty source"
              | Error e -> failtestf "no rows was refused: %s" (DataFrame.errorString e)

          testCase "a source read through the seam primes the incremental seam as its table does"
          <| fun _ ->
              let pipeline = [ Derive("pay", col "salary" .+ litInt 1) ]

              let viaRows =
                  DataFrame.prepareRows people.Schema (rowsByPosition people)
                  |> Result.bind (
                      Incremental.primePrepared DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") pipeline
                  )
                  |> Result.map Incremental.result

              let viaTable =
                  Incremental.prime DataFrame.noResolve Map.empty (RowIdentity.byColumn "name") pipeline people
                  |> Result.map Incremental.result

              Expect.equal (tokenised viaRows) (tokenised viaTable) "the incremental seam takes the seam's source" ]

[<Tests>]
let kernelTests =
    testList
        "Kernels"
        [ testCase "each kernel of the pair answers as the other, and both as the per-row definition"
          <| fun _ ->
              let rng = System.Random 270
              let ints = [| System.Int32.MinValue; System.Int32.MaxValue; -1; 0; 1; 7 |]
              let floats = [| nan; -0.0; 0.0; infinity; -infinity; 1.5; -2.25; 7.0 |]

              let anyInt () =
                  if rng.Next 2 = 0 then
                      ints[rng.Next ints.Length]
                  else
                      rng.Next(-8, 9)

              let anyFloat () =
                  if rng.Next 2 = 0 then
                      floats[rng.Next floats.Length]
                  else
                      float (rng.Next(-8, 9)) / 2.0

              for trial in 1..400 do
                  let count = pick rng [ 0; 1; 15; 16; 17; 31; 32; 33; 63; 64; 65; rng.Next 3000 ]
                  let mask = Array.init count (fun _ -> rng.Next 5 <> 0)
                  let iv = Array.init count (fun _ -> anyInt ())
                  let fv = Array.init count (fun _ -> anyFloat ())
                  let ik = anyInt ()
                  let fk = anyFloat ()

                  for op in allCmpOps do
                      let pi = Kernels.portable.CmpInts op iv mask ik count
                      let ni = Kernels.native.CmpInts op iv mask ik count
                      Expect.equal ni pi (sprintf "trial %d: int %A %d over %d rows" trial op ik count)

                      Expect.equal
                          (bitsOf pi count)
                          (cmpDefinition op count (fun p -> mask[p]) (fun p -> compare iv[p] ik))
                          "the int kernel is the per-row definition"

                      let pf = Kernels.portable.CmpFloats op fv mask fk count
                      let nf = Kernels.native.CmpFloats op fv mask fk count
                      Expect.equal nf pf (sprintf "trial %d: float %A %g over %d rows" trial op fk count)

                      Expect.equal
                          (bitsOf pf count)
                          (cmpDefinition op count (fun p -> mask[p]) (fun p ->
                              // Phase 321: the definition is the SUBSTRATE's order (NaN above
                              // every value, -0.0 = 0.0), not the host's `compare`.
                              Cell.compare (Float fv[p]) (Float fk) |> Option.get))
                          "the float kernel is the per-row definition, NaN and -0.0 included"

                  let a = Kernels.portable.CmpInts CGe iv mask ik count
                  let b = Kernels.portable.CmpFloats CLt fv mask fk count
                  Expect.equal (Kernels.native.And a b) (Kernels.portable.And a b) "And agrees"
                  Expect.equal (Kernels.native.Or a b) (Kernels.portable.Or a b) "Or agrees"

                  Expect.equal
                      (bitsOf (Kernels.portable.And a b) count)
                      (Array.map2 (&&) (bitsOf a count) (bitsOf b count))
                      "And is both"

                  Expect.equal
                      (bitsOf (Kernels.portable.Or a b) count)
                      (Array.map2 (||) (bitsOf a count) (bitsOf b count))
                      "Or is either"

                  let expected =
                      [| for p in 0 .. count - 1 do
                             if Kernels.isSet a p then
                                 p |]

                  Expect.equal
                      (Kernels.portable.Selection a)
                      expected
                      "the portable selection is the set rows, ascending"

                  Expect.equal (Kernels.native.Selection a) expected "the native selection is the set rows, ascending"

          testCase "the morsel runner runs every morsel once, and the portable member stops at the first failure"
          <| fun _ ->
              for m in [ 0; 1; 2; 7 ] do
                  for k in [ Kernels.portable; Kernels.native ] do
                      let ran: int[] = Array.zeroCreate m

                      k.RunMorsels m (fun j ->
                          System.Threading.Interlocked.Increment(&ran[j]) |> ignore
                          true)

                      Expect.equal ran (Array.create m 1) (sprintf "%d morsels, each run once" m)

              let ran: int[] = Array.zeroCreate 5

              Kernels.portable.RunMorsels 5 (fun j ->
                  ran[j] <- 1
                  j <> 2)

              Expect.equal ran [| 1; 1; 1; 0; 0 |] "the portable member stops after the morsel that failed"
              Expect.equal (Kernels.morselCount 0) 0 "no rows, no morsels"
              Expect.equal (Kernels.morselCount Kernels.MorselRows) 1 "a full morsel is one"
              Expect.equal (Kernels.morselCount (Kernels.MorselRows + 1)) 2 "one row more is two"

              Expect.equal
                  (Kernels.morselEnd (Kernels.MorselRows + 1) 1)
                  (Kernels.MorselRows + 1)
                  "the last morsel is short"

          testCase "the transform law vectors answer byte-identically through both members of the pair"
          <| fun _ ->
              let path =
                  System.IO.Path.Combine(OwnedConformance.root (), "laws", "transform-laws.json")

              let doc =
                  match Json.parse (System.IO.File.ReadAllText path) with
                  | Ok d -> d
                  | Error m -> failtestf "the vector file did not parse: %s" m

              // Phase 321: the evalPipeline vectors; the columnOp and delta kinds run no pipeline.
              let vectors =
                  match jsonMember "vectors" doc with
                  | Some(JArr items) -> items |> List.filter (fun v -> jsonText "case" v = Some "evalPipeline")
                  | _ -> failtest "the vector file carries no vectors"

              Expect.isGreaterThan vectors.Length 0 "there are vectors to run"

              for v in vectors do
                  let id = jsonText "id" v |> Option.defaultValue "?"
                  let input = jsonMember "input" v |> Option.get
                  let expected = jsonMember "expected" v |> Option.get

                  let pipeline =
                      match DataFrameCodec.decodePipeline (jsonText "pipeline" input |> Option.get) with
                      | Ok p -> p
                      | Error e -> failtestf "%s: the pipeline did not decode (%s)" id (ColumnCodec.errorString e)

                  let table =
                      match ColumnCodec.decode (jsonText "source" input |> Option.get) with
                      | Ok(Embedded t) -> t
                      | other -> failtestf "%s: the source is not an embedded table (%A)" id other

                  let portable = evalWith Kernels.portable Map.empty pipeline table
                  let native = evalWith Kernels.native Map.empty pipeline table
                  Expect.equal (wireOf native) (wireOf portable) (sprintf "%s: the two members agree" id)

                  Expect.equal
                      (wireOf (evalWith (Kernels.nativeFrom 2) Map.empty pipeline table))
                      (wireOf portable)
                      (sprintf "%s: the native member partitioning from two rows agrees" id)

                  match jsonText "verdict" expected, portable with
                  | Some "ok", Ok t ->
                      // The pair agree byte for byte above; against the vector, the certifying host's
                      // comparison (Phase 559, D44) — exact outside the host-rounded columns it names.
                      match
                          VectorTolerance.tableAgrees
                              (VectorTolerance.ofExpected expected)
                              (jsonText "table" expected |> Option.get)
                              (ColumnCodec.encode (Embedded t))
                      with
                      | None -> ()
                      | Some why -> failtestf "%s: the answer is not the vector's: %s" id why
                  | Some "error", Error _ -> ()
                  | verdict, r -> failtestf "%s: the vector says %A, the pair answered %A" id verdict r

          testCase "a generated sample over the whole algebra answers byte-identically through both members"
          <| fun _ ->
              let mutable compared = 0

              for table, pipeline in frameSample 270 400 do
                  let portable = evalWith Kernels.portable typedEnv pipeline table
                  let native = evalWith Kernels.native typedEnv pipeline table
                  Expect.equal (wireOf native) (wireOf portable) (sprintf "the members agree over %A" pipeline)


                  Expect.equal
                      (wireOf (evalWith (Kernels.nativeFrom 2) typedEnv pipeline table))
                      (wireOf portable)
                      (sprintf "the native member partitioning from two rows agrees over %A" pipeline)

                  Expect.equal
                      (wireOf native)
                      (wireOf (DataFrame.evalPipelineInEnv typedEnv pipeline table))
                      "and the host is the native member"

                  compared <- compared + 1

              Expect.equal compared 400 "every draw compared"

          testCase
              "over frames many morsels long, Filter, Derive and the float aggregates answer byte-identically through both members"
          <| fun _ ->
              // Frames of two to three morsels, so the native member runs morsels on the thread
              // pool and the comparison kernels read whole vectors; the float `Sum` / `Mean` /
              // `StdDev` over what the steps kept are the reductions a reassociation would move.
              let rng = System.Random 2700
              let mutable kernelPaths = 0

              for trial in 1..4 do
                  let n = Kernels.MorselRows * (2 + rng.Next 2) + rng.Next 100
                  let table = conformingTable rng n
                  let frame = Frame.ofTable table
                  let pred = kernelPred rng 3

                  if
                      DataFrame.filterBits Kernels.host frame (DataFrame.resolveExpr typedEnv frame.Cols pred)
                      |> Option.isSome
                  then
                      kernelPaths <- kernelPaths + 1

                  let key = pick rng [ "b"; "s"; "d" ]

                  let pipelines =
                      [ [ Filter pred; GroupBy([ key ], floatAggs "f") ]
                        [ Filter(genExpr rng 2); GroupBy([ key ], floatAggs "g") ]
                        [ Derive("x", genExpr rng 2)
                          Filter(kernelPred rng 2)
                          GroupBy([ key ], floatAggs "f") ]
                        [ Transform.sortBy [ "g", Desc ]; Filter pred; Derive("y", col "f" .* col "g") ] ]

                  for pipeline in pipelines do
                      let portable = evalWith Kernels.portable typedEnv pipeline table
                      let native = evalWith Kernels.native typedEnv pipeline table

                      Expect.equal
                          (wireOf native)
                          (wireOf portable)
                          (sprintf "trial %d: the members agree over %d rows and %A" trial n pipeline)

              Expect.equal kernelPaths 4 "every drawn kernel predicate took the comparison kernels"

          testCase "the first error in row order answers, whichever morsel meets it"
          <| fun _ ->
              // Two rows overflow `i + j`, one in the second morsel and one in the third, each with
              // its own message; the earlier one is the answer, as a sequential walk gives it.
              let n = Kernels.MorselRows * 3 + 10
              let early = Kernels.MorselRows + 100
              let late = Kernels.MorselRows * 2 + 5

              let table =
                  tbl
                      [ Field.create "i" IntType; Field.create "j" IntType ]
                      [ column
                            "i"
                            IntType
                            [ for p in 0 .. n - 1 -> Int(if p = early || p = late then System.Int32.MaxValue else 0) ]
                        column
                            "j"
                            IntType
                            [ for p in 0 .. n - 1 ->
                                  Int(
                                      if p = early then 1
                                      elif p = late then 2
                                      else p % 7
                                  ) ] ]

              let sum = col "i" .+ col "j"

              for pipeline in [ [ Derive("s", sum) ]; [ Filter(sum .> litInt 0) ] ] do
                  let portable = evalWith Kernels.portable Map.empty pipeline table
                  let native = evalWith Kernels.native Map.empty pipeline table
                  Expect.equal (wireOf native) (wireOf portable) "the members agree"

                  match portable with
                  | Error e ->
                      Expect.stringContains (DataFrame.errorString e) "2147483648" "the earlier row's overflow answers"
                  | Ok _ -> failtest "an overflowing row refuses the step"

          testCase "a float Sum over a kept selection is the left-to-right fold of the kept rows, on both members"
          <| fun _ ->
              // Values whose sum depends on the order it is taken in: a reassociated reduction —
              // per-morsel partial sums, a vector accumulator — lands on a different last bit.
              let rng = System.Random 27
              let n = Kernels.MorselRows * 3 + 77
              let iv = Array.init n (fun _ -> rng.Next(-5, 6))

              let fv =
                  Array.init n (fun _ -> float (rng.Next 1000) * 0.1 + 1e-7 * float (rng.Next 1000))

              let table =
                  tbl
                      [ Field.create "i" IntType; Field.create "f" FloatType ]
                      [ column "i" IntType [ for v in iv -> Int v ]
                        column "f" FloatType [ for v in fv -> Float v ] ]

              let pipeline =
                  [ Filter(col "i" .>= litInt 0)
                    Derive("one", litInt 1)
                    GroupBy(
                        [ "one" ],
                        [ { Name = "sum"
                            Fn = Sum
                            Of = "f"
                            Weight = None } ]
                    ) ]

              let mutable fold = 0.0

              for p in 0 .. n - 1 do
                  if iv[p] >= 0 then
                      fold <- fold + fv[p]

              // The teeth: the same rows summed per morsel and the partials then added land elsewhere,
              // so a reassociating kernel could not pass the assertion below by accident.
              let partials =
                  [ for j in 0 .. Kernels.morselCount n - 1 ->
                        let mutable s = 0.0

                        for p in Kernels.morselStart j .. Kernels.morselEnd n j - 1 do
                            if iv[p] >= 0 then
                                s <- s + fv[p]

                        s ]

              Expect.notEqual
                  (System.BitConverter.DoubleToInt64Bits(List.sum partials))
                  (System.BitConverter.DoubleToInt64Bits fold)
                  "the sample is order-sensitive"

              for k in [ Kernels.portable; Kernels.native ] do
                  match evalWith k Map.empty pipeline table with
                  | Ok t ->
                      match cellsOf "sum" t with
                      | [ Float s ] ->
                          Expect.equal
                              (System.BitConverter.DoubleToInt64Bits s)
                              (System.BitConverter.DoubleToInt64Bits fold)
                              "the sum is the sequential fold, to the last bit"
                      | other -> failtestf "one sum expected, got %A" other
                  | Error e -> failtestf "evaluation failed: %s" (DataFrame.errorString e) ]

// ---------------------------------------------------------------------------
//  Phase 344 — the gathering verbs across threads. The native member sorts
//  in parallel (a merge sort over the packed keys, or over the positions under
//  the total order), takes the top-n a range of rows at a time, scans a
//  window's partitions on the thread pool and probes the join a range of left
//  rows at a time. Each is held equal to the portable member byte for byte,
//  with the threshold lowered so that small frames take the parallel paths.
// ---------------------------------------------------------------------------

/// The native member partitioning from every size the laws need: from two rows, so the
/// generated frames take the parallel paths, and as shipped.
let private parallelMembers: (string * KernelSet) list =
    [ "native from 2 rows", Kernels.nativeFrom 2
      "native from 1 row", Kernels.nativeFrom 1
      "native", Kernels.native ]

[<Tests>]
let parallelKernelTests =
    testList
        "Kernels across threads"
        [ testCase "the parallel sorts answer the portable sorts, over packed keys and under a total order"
          <| fun _ ->
              let rng = System.Random 344

              for n in [ 0; 1; 2; 3; 7; 64; 1000; 5003 ] do
                  // Distinct finite non-negative keys, as `Ordering` packs them: a key, then the position.
                  let keys = Array.init n (fun i -> float (rng.Next 50) * float n + float i)
                  let expected = Array.sort keys

                  for name, k in parallelMembers do
                      let mine = Array.copy keys
                      k.SortFinite mine
                      Expect.equal mine expected (sprintf "%s sorts %d packed keys" name n)

                  // A tie-heavy key under the total order that breaks ties by position.
                  let key = Array.init n (fun _ -> rng.Next 4)

                  let cmp (a: int) (b: int) =
                      let c = compare key[a] key[b]
                      if c <> 0 then c else compare a b

                  let expectedPositions = Array.init n id
                  Kernels.portable.SortPositions expectedPositions cmp

                  Expect.equal
                      expectedPositions
                      (Array.init n id |> Array.sortWith cmp)
                      "the portable member sorts the positions under the order"

                  for name, k in parallelMembers do
                      let mine = Array.init n id
                      k.SortPositions mine cmp
                      Expect.equal mine expectedPositions (sprintf "%s sorts %d positions" name n)

          // D73: a range's bound in floats is the bound in `int64` — the claim that lets the browser
          // compute it without an emulated integer — over row counts to a billion and every partition
          // count a kernel set answers.
          testCase "a range's bound in floats is its bound in int64, every row count and partition count"
          <| fun _ ->
              let rng = System.Random 73

              let counts =
                  [ 0
                    1
                    2
                    7
                    63
                    64
                    65
                    1000
                    32767
                    32768
                    131072
                    1_000_000
                    999_999_937
                    1_000_000_000 ]
                  @ [ for _ in 1..200 -> rng.Next(0, 1_000_000_001) ]

              for n in counts do
                  for parts in 1..64 do
                      for j in 0..parts do
                          let expected = int (int64 n * int64 j / int64 parts)
                          let actual = Ranges.bound n parts j

                          if actual <> expected then
                              failtestf "n %d, %d parts, range %d: %d, not %d" n parts j actual expected

          testCase "partitions: the portable member answers one, the native one below its threshold"
          <| fun _ ->
              for n in [ 0; 1; 100; Kernels.PartitionRows - 1; Kernels.PartitionRows; 10_000_000 ] do
                  Expect.equal (Kernels.portable.Partitions n) 1 "the portable member is one partition"

              Expect.equal (Kernels.native.Partitions(Kernels.PartitionRows - 1)) 1 "below the threshold, one"
              Expect.isGreaterThan (Kernels.native.Partitions Kernels.PartitionRows) 1 "from it, more"
              Expect.isLessThanOrEqual (Kernels.native.Partitions 10_000_000) 64 "never more than 64"

          testCase
              "over frames thousands of rows long, the sorts, the top-n, the windows and the join answer byte-identically on every member"
          <| fun _ ->
              let rng = System.Random 3440
              let mutable compared = 0

              for trial in 1..3 do
                  let n = 2000 + rng.Next 3000
                  let table = conformingTable rng n

                  // A right table keyed by a few of the left's strings, some repeated, and one null.
                  let right =
                      let keys = [ for _ in 1..12 -> conformingCell rng StringType ] @ [ Null ]

                      tbl
                          [ Field.create "rs" StringType; Field.create "rv" IntType ]
                          [ column "rs" StringType (keys @ keys)
                            column "rv" IntType [ for i in 1 .. 2 * keys.Length -> Int i ] ]

                  // Wide keys whose ranges cannot pack with the position (four of about `n` values
                  // each), led by a key of three values: the positions sorted under the total order.
                  let wide =
                      tbl
                          [ Field.create "v" IntType
                            Field.create "u" IntType
                            Field.create "w" FloatType
                            Field.create "x" IntType ]
                          [ column "v" IntType [ for _ in 1..n -> if rng.Next 9 = 0 then Null else Int(rng.Next 3) ]
                            column "u" IntType [ for _ in 1..n -> Int(rng.Next(0, n / 2)) ]
                            column "w" FloatType [ for _ in 1..n -> Float(float (rng.Next(0, n)) / 8.0) ]
                            column "x" IntType [ for _ in 1..n -> Int(rng.Next()) ] ]

                  let wideOrder = [ "v", Asc; "u", Desc; "w", Asc; "x", Asc ]

                  let windowOf part order fn over =
                      Window
                          { PartitionBy = part
                            OrderBy = order
                            Fn = fn
                            Of = over
                            As = "out" }

                  let cases: (Table * Transform list) list =
                      [ // Tie-heavy sorts: bool keys, packed with the position.
                        table, [ Transform.sortBy [ "b", Asc; "c", Desc ] ]
                        table, [ Transform.sortBy [ "s", Desc; "f", Asc ] ]
                        wide, [ Transform.sortBy wideOrder ]
                        // The top-n: a window inside the frame, and one reaching its end.
                        table, [ Transform.sortBy [ "b", Asc; "i", Desc ]; Transform.limit 25 3 ]
                        wide, [ Transform.sortBy wideOrder; Transform.limit 40 0 ]
                        table, [ Transform.sortBy [ "c", Asc ]; Transform.limit (n - 5) 2 ]
                        // Windows over few partitions and over many, with folds whose bytes a
                        // reassociated running total would move.
                        table, [ windowOf [ "b" ] [ "i", Asc ] CumulSum "f" ]
                        table, [ windowOf [ "s" ] [ "f", Desc ] Rank "f" ]
                        table, [ windowOf [ "c"; "b" ] [ "g", Asc; "j", Desc ] CompetitionRank "f" ]
                        table, [ windowOf [ "t" ] [ "i", Asc ] RollingMean "g" ]
                        table, [ windowOf [] [ "f", Asc ] CumulSum "g" ]
                        wide, [ windowOf [ "v" ] [ "u", Desc; "w", Asc; "x", Asc ] CumulSum "w" ]
                        // The grouping, whose float aggregates are left-to-right folds.
                        table, [ GroupBy([ "s" ], floatAggs "f") ]
                        table, [ Filter(kernelPred rng 2); GroupBy([ "b"; "t" ], floatAggs "g") ] ]
                      // The join: the four combining kinds and the two filtering ones.
                      @ [ for how in [ Inner; Left; Right; Outer; Semi; Anti ] ->
                              table, [ Join(Embedded right, [ "s", "rs" ], how) ] ]

                  for source, pipeline in cases do
                      let portable = wireOf (evalWith Kernels.portable typedEnv pipeline source)

                      for name, k in parallelMembers do
                          Expect.equal
                              (wireOf (evalWith k typedEnv pipeline source))
                              portable
                              (sprintf "trial %d, %d rows: %s agrees over %A" trial n name pipeline)

                      compared <- compared + 1

              Expect.equal compared (3 * 20) "every case compared"

          // D68: a grouping's aggregates fed by row ranges and merged in range order, and its typed
          // streams emitted across group ranges, answer byte for byte what one feed and one emit in
          // order do: every streamed aggregate over int, float, string, date, timestamp and decimal
          // columns, few groups (the merge) and many (the emit), on every member. One aggregate a
          // pipeline, so that one refusal does not make the others' comparison an error against the
          // same error. `j` is replaced by small ints, whose sums fit, while `i`'s overflow stays; `g`
          // by doubles whose sums round, so a sum added by ranges moves its last bits; and `x`, an
          // int column held as text with three cells that are not ints, defers the groups those
          // cells fall in, wherever in the rows they are.
          testCase
              "a grouping's aggregates fed and emitted across threads answer the sequential grouping, byte for byte"
          <| fun _ ->
              let rng = System.Random 67

              let aggs =
                  [ for c in [ "i"; "j"; "f"; "g" ] do
                        for fn in [ Count; Sum; Mean; Min; Max; First; Last ] ->
                            { Name = "out"
                              Fn = fn
                              Of = c
                              Weight = None } ]
                  @ [ for c in [ "s"; "d"; "ts"; "m" ] do
                          for fn in [ Count; Min; Max; First; Last ] ->
                              { Name = "out"
                                Fn = fn
                                Of = c
                                Weight = None } ]
                  @ [ for fn in [ Count; Sum; First; Last ] ->
                          { Name = "out"
                            Fn = fn
                            Of = "x"
                            Weight = None } ]

              let mutable compared = 0
              let mutable answered = 0

              for trial in 1..2 do
                  let n = 2000 + rng.Next 3000
                  let wide = conformingTable rng n
                  let misfits = set [ for _ in 1..3 -> rng.Next n ]

                  let replaced (f: Field) (c: Column) : Column =
                      match f.Name with
                      | "j" ->
                          column
                              "j"
                              IntType
                              [ for _ in 1..n -> if rng.Next 8 = 0 then Null else Int(rng.Next(-1000, 1000)) ]
                      | "g" ->
                          column
                              "g"
                              FloatType
                              [ for _ in 1..n ->
                                    if rng.Next 8 = 0 then
                                        Null
                                    else
                                        Float(rng.NextDouble() * 1000.0 - 500.0) ]
                      | _ -> c

                  let table =
                      { Schema = wide.Schema @ [ Field.create "x" IntType ]
                        Columns =
                          List.map2 replaced wide.Schema wide.Columns
                          @ [ column
                                  "x"
                                  StringType
                                  [ for r in 0 .. n - 1 ->
                                        if misfits.Contains r then
                                            Str "mistyped"
                                        else
                                            Str(string (r % 50)) ] ] }

                  for keys in [ [ "b" ]; [ "s" ]; [ "b"; "c" ]; [ "i" ] ] do
                      for agg in aggs do
                          for pipeline in
                              [ [ GroupBy(keys, [ agg ]) ]
                                [ Filter(kernelPred rng 2); GroupBy(keys, [ agg ]) ] ] do
                              let reference = evalWith Kernels.portable typedEnv pipeline table
                              let portable = wireOf reference

                              if Result.isOk reference then
                                  answered <- answered + 1

                              for name, k in parallelMembers do
                                  Expect.equal
                                      (wireOf (evalWith k typedEnv pipeline table))
                                      portable
                                      (sprintf
                                          "trial %d, %d rows, keys %A, %A of %s: %s agrees"
                                          trial
                                          n
                                          keys
                                          agg.Fn
                                          agg.Of
                                          name)

                              compared <- compared + 1

              Expect.equal compared (2 * 4 * aggs.Length * 2) "every case compared"
              Expect.isGreaterThan answered (compared * 3 / 4) "most comparisons are of answers, not of refusals"

          // D68, at the stream: a typed column holds no cell of another type, so through the
          // evaluator a deferral reaches every row or none. A boxed vector holds one anywhere, and
          // a slot deferred by a later range only must defer after the merge.
          testCase "a stream fed by ranges and merged answers the stream fed in order, its deferrals included"
          <| fun _ ->
              let rng = System.Random 671

              for trial in 1..30 do
                  let n = 200 + rng.Next 3000
                  let groups = 1 + rng.Next 12
                  let slotOf = Array.init n (fun _ -> rng.Next groups)
                  let phys = Array.init n id
                  let present () = Array.init n (fun _ -> rng.Next 9 > 0)

                  let boxed =
                      Cells(
                          Array.init n (fun _ ->
                              match rng.Next 40 with
                              | 0 -> Null
                              | 1 -> Str "x"
                              | _ -> Int(rng.Next(-50, 50)))
                      )

                  let vectors =
                      [ IntType, boxed
                        IntType, Ints(Array.init n (fun _ -> rng.Next(-50, 50)), present ())
                        FloatType, Floats(Array.init n (fun _ -> float (rng.Next 100) / 4.0), present ()) ]

                  for ty, v in vectors do
                      for fn in [ Count; Sum; Mean; Min; Max; First; Last ] do
                          let one = DataFrame.GroupAgg.Stream(fn, ty, v, groups, DataFrame.GroupAgg.Exact)
                          one.FeedAll(slotOf, phys)
                          let merged = DataFrame.GroupAgg.Stream(fn, ty, v, groups, DataFrame.GroupAgg.Exact)
                          DataFrame.GroupAgg.feedAcross (Kernels.nativeFrom 2) merged groups slotOf phys

                          for g in 0 .. groups - 1 do
                              Expect.equal
                                  (merged.TryCell g)
                                  (one.TryCell g)
                                  (sprintf "trial %d, %A over %A, slot %d" trial fn ty g)

          // D70: a join's output columns written by ranges of their rows are the vectors one pass
          // writes, carriers and masks included, over every carrier, with pads and without.
          testCase "a gather written by ranges of its rows is the gather, every carrier, padded and not"
          <| fun _ ->
              let rng = System.Random 70

              for trial in 1..20 do
                  let n = 1 + rng.Next 400
                  let present () = Array.init n (fun _ -> rng.Next 7 > 0)

                  let vectors =
                      [ Ints(Array.init n (fun _ -> rng.Next()), present ())
                        Floats(Array.init n (fun _ -> float (rng.Next 1000) / 8.0), present ())
                        Bools(Array.init n (fun _ -> rng.Next 2 = 0), present ())
                        Strs(StringType, Array.init n (fun i -> "s" + string i), present ())
                        Dates(Array.init n (fun _ -> rng.Next 40000), present ())
                        Stamps(
                            TimeUnit.Milliseconds,
                            Array.init n (fun _ -> float (rng.Next 100000)),
                            Array.init n (fun _ -> rng.Next 1000),
                            present ()
                        )
                        Stamps(TimeUnit.Seconds, Array.init n (fun _ -> float (rng.Next 100000)), null, present ())
                        Decs(
                            Array.init n (fun _ -> float (rng.Next 10000)),
                            2,
                            Array.init n (fun i -> string i),
                            present ()
                        )
                        Cells(Array.init n (fun i -> if i % 5 = 0 then Null else Int i)) ]

                  let m = rng.Next 900
                  let rows = Array.init m (fun _ -> rng.Next n)
                  let padded = rows |> Array.map (fun r -> if rng.Next 4 = 0 then -1 else r)

                  for v in vectors do
                      for parts in [ 1; 3; 16 ] do
                          Expect.equal
                              (Vec.gatherRanges Kernels.native.RunMorsels parts v rows)
                              (Vec.gather v rows)
                              (sprintf "trial %d, %d parts: the gather" trial parts)

                          Expect.equal
                              (Vec.gatherRanges Kernels.native.RunMorsels parts v padded)
                              (Vec.gatherOrNull v padded)
                              (sprintf "trial %d, %d parts: the padded gather" trial parts)

          // D72: a join over right sides of three shapes — each key once, a few keys many times, many
          // keys several times — answers on every member what the portable member answers, for every
          // join kind, with unmatched rows and nulls on both sides. Written for a parallel slot listing
          // and right-only pass that D72 measured and did not keep; it holds D69's and D70's paths.
          testCase "a join over right sides of every shape answers on every member what the sequential join answers"
          <| fun _ ->
              let rng = System.Random 72
              let mutable compared = 0

              for trial in 1..3 do
                  let n = 2000 + rng.Next 2000

                  let keyOf (h: int) =
                      if h < 0 then Null else Str("k" + string h)

                  let leftKeys =
                      [ for _ in 1..n -> if rng.Next 20 = 0 then -1 else rng.Next(n + n / 4) ]

                  let rights =
                      [ "each key once", [ for h in 0 .. n - 1 -> (h * 7919) % n ]
                        "a few keys", [ for _ in 1..n -> if rng.Next 30 = 0 then -1 else rng.Next 9 ]
                        "many keys, repeated", [ for _ in 1..n -> if rng.Next 30 = 0 then -1 else rng.Next(n / 3) ] ]

                  let left =
                      tbl
                          [ Field.create "k" StringType; Field.create "v" IntType ]
                          [ column "k" StringType (leftKeys |> List.map keyOf)
                            column "v" IntType [ for i in 1..n -> Int i ] ]

                  for shape, keys in rights do
                      let right =
                          tbl
                              [ Field.create "rk" StringType; Field.create "w" IntType ]
                              [ column "rk" StringType (keys |> List.map keyOf)
                                column "w" IntType [ for j in 1 .. keys.Length -> Int j ] ]

                      for how in [ Inner; Left; Right; Outer; Semi; Anti ] do
                          let pipeline = [ Join(Embedded right, [ "k", "rk" ], how) ]
                          let portable = wireOf (evalWith Kernels.portable typedEnv pipeline left)

                          for name, k in parallelMembers do
                              Expect.equal
                                  (wireOf (evalWith k typedEnv pipeline left))
                                  portable
                                  (sprintf "trial %d, %s, %A: %s agrees" trial shape how name)

                          compared <- compared + 1

              Expect.equal compared (3 * 3 * 6) "every case compared" ]

// ---------------------------------------------------------------------------
//  Phase 327 — the in-place refresh over a sort or a limit. A one-cell edit
//  leaves every row at its slot, so the refresh builds its frame without
//  re-counting the unchanged columns and reads the row-local steps ahead of the
//  first sort or limit in place; every step after it takes the general reading,
//  because a sort reorders the frame and a limit lets a row the delta did not
//  name enter or leave its window. Held here against the reference over chains
//  of in-place edits, on the shapes where that distinction decides the answer.
// ---------------------------------------------------------------------------

[<Tests>]
let inPlaceOrderingTests =
    testList
        "Incremental — in place over a sort or a limit (Phase 327)"
        [ testCase
              "chains of one-cell edits refresh to the reference answer over sorts, limits and the steps after them"
          <| fun _ ->
              let idw = RowIdentity.byColumn "id"

              let ok r =
                  match r with
                  | Ok v -> v
                  | Error e -> failtestf "unexpected error %A" e

              let pipelines: Transform list list =
                  [ [ Filter(col "a" .>= litInt 0)
                      Transform.sortBy [ "a", Desc ]
                      Transform.limit 3 0 ]
                    [ Filter(col "a" .>= litInt 0)
                      Transform.sortBy [ "a", Desc ]
                      Transform.limit 3 0
                      Derive("x", col "b" .* litInt 2) ]
                    [ Filter(col "a" .>= litInt 0)
                      Transform.limit 4 1
                      Derive("x", col "a" .+ col "b")
                      Filter(col "x" .> litInt 3) ]
                    [ Derive("x", col "a" .* litInt 3)
                      Transform.sortBy [ "b", Asc; "x", Desc ]
                      Filter(col "b" .<> litInt 2)
                      Transform.limit 5 0 ]
                    [ Transform.sortBy [ "a", Asc ]
                      Derive("x", col "a" .- col "b")
                      Transform.limit 2 2 ] ]

              let rng = System.Random 3272
              let mutable ticks = 0

              for p in pipelines do
                  for _ in 1..40 do
                      let n = 1 + rng.Next 12

                      let mk (a: int[]) (b: int[]) : Table =
                          { Schema =
                              [ Field.create "id" IntType
                                Field.create "a" IntType
                                Field.create "b" IntType ]
                            Columns =
                              [ column "id" IntType [ for i in 0 .. n - 1 -> Int i ]
                                column "a" IntType [ for v in a -> if v = 99 then Null else Int v ]
                                column "b" IntType [ for v in b -> Int v ] ] }

                      let a = Array.init n (fun _ -> if rng.Next 8 = 0 then 99 else rng.Next(-3, 6))
                      let b = Array.init n (fun _ -> rng.Next 4)
                      let mutable prior = mk a b
                      let mutable state = ok (Incremental.primeOn idw p prior)

                      for _ in 1..6 do
                          // One cell of `a` or `b` edited, every other column's list kept by reference:
                          // the delta finds every row in place.
                          let i = rng.Next n
                          let edited = if rng.Next 2 = 0 then "a" else "b"

                          let value =
                              if edited = "a" && rng.Next 6 = 0 then
                                  Null
                              else
                                  Int(rng.Next(-3, 6))

                          let next =
                              { prior with
                                  Columns =
                                      prior.Columns
                                      |> List.map (fun c ->
                                          if c.Name <> edited then
                                              c
                                          else
                                              KitColumn.create
                                                  c.Name
                                                  c.Type
                                                  ((Column.toCells c)
                                                   |> List.mapi (fun j x -> if j = i then value else x))) }

                          let delta = ok (Delta.diff idw prior next)
                          state <- ok (Incremental.refreshOn idw p state delta next)
                          ticks <- ticks + 1

                          Expect.equal
                              (tokenised (Ok(Incremental.result state)))
                              (tokenised (DataFrame.evalPipeline p next))
                              (sprintf "%A after editing %s at row %d" p edited i)

                          prior <- next

              Expect.isGreaterThan ticks 1000 "the sample refreshed" ]

// ---- Phase 324: window and sort under order codes ----

/// One cell of a column of `ty` for the ordering laws: duplicates, nulls, `NaN`, both zeros and the
/// infinities among the floats, two spellings of one decimal, ordinal-only string distinctions, and
/// int values either in a narrow band or at int32's ends (`wide`), whose span no offset code covers.
/// In a `dirty` column one cell in eight is outside the type, so the column packs boxed and takes the
/// comparator path.
let private orderCell (rng: System.Random) (ty: ColumnType) (wide: bool) : Cell =
    let pick (xs: Cell[]) = xs[rng.Next xs.Length]

    match ty with
    | IntType when wide ->
        pick
            [| Null
               Int System.Int32.MaxValue
               Int System.Int32.MinValue
               Int 0
               Int 5
               Int 5
               Int -7 |]
    | IntType -> if rng.Next 6 = 0 then Null else Int(rng.Next(-3, 4))
    | FloatType ->
        pick
            [| Null
               Float 0.0
               Float -0.0
               Float nan
               Float infinity
               Float -infinity
               Float 1.5
               Float 1.5
               Float -2.25
               Float 1e-300 |]
    | DecimalType ->
        pick
            [| Null
               Decimal "1.50"
               Decimal "1.5"
               Decimal "-2"
               Decimal "0.10"
               Decimal "3" |]
    | BoolType -> pick [| Null; Bool true; Bool false |]
    | DateType -> pick [| Null; Date "2026-01-02"; Date "2025-12-31"; Date "2026-01-02" |]
    | _ -> pick [| Null; Str "b"; Str "a"; Str ""; Str "B"; Str "ab"; Str "a" |]

let private orderTypes =
    [| IntType; FloatType; DecimalType; StringType; BoolType; DateType |]

/// Case `seed` of the ordering laws: a table of 0 to 40 rows over five columns (the fifth an int
/// column whose values may span int32), read through a selection that drops and permutes rows.
let private orderCase (seed: int) : Frame =
    let rng = System.Random seed
    let n = if rng.Next 10 = 0 then rng.Next 3 else rng.Next 41
    let types = Array.init 4 (fun _ -> orderTypes[rng.Next orderTypes.Length])
    let wide = rng.Next 2 = 0

    let schema =
        [ for j in 0..3 -> Field.create (sprintf "c%d" j) types[j] ]
        @ [ Field.create "w" IntType ]

    let columns =
        [ for j in 0..3 ->
              // A dirty column (Phase 423) is drawn WHOLLY under another type than its schema entry:
              // the one disagreement a Core `1.0.0` table can hold, which the frame reads boxed, so
              // the law reaches the comparator path. A single cell of another type among typed ones
              // is no longer a column state (`KitColumn.create` draws it absent).
              let dirty = rng.Next 6 = 0

              let drawn =
                  if dirty then
                      let own = System.Array.IndexOf(orderTypes, types[j])
                      orderTypes[(own + 1 + rng.Next(orderTypes.Length - 1)) % orderTypes.Length]
                  else
                      types[j]

              // Built under the DRAWN type and placed under the schema's field (the table the `h`
              // case of the boundary laws builds by hand): the frame reads it boxed.
              KitColumn.create (sprintf "c%d" j) drawn [ for _ in 1..n -> orderCell rng drawn false ] ]
        @ [ KitColumn.create "w" IntType [ for _ in 1..n -> orderCell rng IntType wide ] ]

    let f = Frame.ofTable { Schema = schema; Columns = columns }
    // A selection: some physical rows dropped, the rest shuffled.
    let kept = [| 0 .. n - 1 |] |> Array.filter (fun _ -> rng.Next 5 <> 0)

    for i in kept.Length - 1 .. -1 .. 1 do
        let j = rng.Next(i + 1)
        let t = kept[i]
        kept[i] <- kept[j]
        kept[j] <- t

    if rng.Next 3 = 0 then f else Frame.select f kept

/// One to three sort keys over the case's columns, each in a random direction.
let private orderKeysOf (rng: System.Random) : (int * SortDir) list =
    [ for _ in 1 .. 1 + rng.Next 3 -> rng.Next 5, (if rng.Next 2 = 0 then Asc else Desc) ]

/// The reference order: the stable `List.sortWith` under the pinned row comparator the evaluator
/// sorted with before Phase 324, over the frame's rows in logical order.
let private referenceOrder (rows: Cell[][]) (keys: (int * SortDir) list) : int list =
    List.sortWith (fun a b -> DataFrame.compareResolved keys rows[a] rows[b]) [ 0 .. rows.Length - 1 ]

/// The ordering law over `seeds` under `perturbation`: wherever every key is coded, the coded
/// permutation — packed, and compared as a code tuple — is the reference order, and two rows share
/// their codes exactly when the reference comparator calls them equal. Returns the failures and how
/// many cases were coded and how many fell to the comparator.
let private orderingLaw (perturbation: DataFrame.Ordering.Perturbation) (seeds: int seq) =
    let failures = ResizeArray<string>()
    let mutable coded = 0
    let mutable boxed = 0
    let mutable packed = 0

    for seed in seeds do
        let f = orderCase seed
        let rng = System.Random(seed + 7)
        let keys = orderKeysOf rng
        let rows = Frame.rowsOf f
        let phys = Frame.physical f
        let n = rows.Length
        let expected = referenceOrder rows keys
        let keyVecs = keys |> List.map (fun (ci, dir) -> f.Vecs[ci], dir) |> List.toArray

        match DataFrame.Ordering.codesAll keyVecs phys with
        | ValueNone -> boxed <- boxed + 1
        | ValueSome codes ->
            coded <- coded + 1
            let o = DataFrame.Ordering.build perturbation null 0 codes n

            if not (isNull o.Packed) then
                packed <- packed + 1

            for label, order in [ "packed", o; "tuple", { o with Packed = null } ] do
                let got = DataFrame.Ordering.permutation order |> List.ofArray

                if got <> expected then
                    failures.Add(sprintf "seed %d keys %A (%s): coded %A, reference %A" seed keys label got expected)

            for a in 0 .. n - 1 do
                for b in 0 .. n - 1 do
                    let same = DataFrame.Ordering.sameCodes codes a b
                    let tied = DataFrame.compareResolved keys rows[a] rows[b] = 0

                    if same <> tied then
                        failures.Add(
                            sprintf "seed %d keys %A: rows %d and %d share codes %b, tie %b" seed keys a b same tied
                        )

    List.ofSeq failures, coded, boxed, packed

/// `compareCells` as the reference window read it (Phase 277's decimal arm included).
let private refCompareCells (a: Cell) (b: Cell) : int option =
    let num c =
        match c with
        | Int i -> float i
        | Float x -> x
        | _ -> nan

    match a, b with
    | (Int _ | Float _), (Int _ | Float _) -> Some(Kernels.compareFloat (num a) (num b))
    | Decimal _, (Decimal _ | Int _)
    | Int _, Decimal _ -> Cell.compare a b
    | Bool x, Bool y -> Some(compare x y)
    | Str x, Str y
    | Date x, Date y
    | Timestamp x, Timestamp y -> Some(System.String.CompareOrdinal(x, y))
    | _ -> None

/// The reference `Window` column — the row-list algorithm the evaluator ran before Phase 324,
/// kept here as the oracle: each partition's rows gathered by `CellKey`, sorted with the stable
/// `List.sortWith` under `compareResolved`, the function computed over the ordered list, and the
/// outputs scattered back to the rows' positions, a NaN as `Double.NaN`'s bits (Phase 404).
let private referenceWindow (cols: Schema) (rows: Cell[][]) (spec: WindowSpec) : Cell[] =
    let idx name =
        cols |> List.tryFindIndex (fun f -> f.Name = name)

    let sourceIsDecimal =
        cols |> List.exists (fun f -> f.Name = spec.Of && f.Type = DecimalType)

    let partIdx = spec.PartitionBy |> List.choose idx |> List.toArray
    let orderKeys = DataFrame.resolveSortKeys cols spec.OrderBy
    let slots = DataFrame.CellKey.slots ()
    let probe: Cell[] = Array.zeroCreate partIdx.Length
    let parts = ResizeArray<ResizeArray<int * Cell[]>>()

    rows
    |> Array.iteri (fun i row ->
        for j in 0 .. partIdx.Length - 1 do
            probe[j] <- row[partIdx[j]]

        match slots.TryGetValue probe with
        | true, p -> parts[p].Add((i, row))
        | _ ->
            slots[Array.copy probe] <- parts.Count
            parts.Add(ResizeArray [ i, row ]))

    let ofIdx = idx spec.Of

    let valueAt (row: Cell[]) =
        match ofIdx with
        | Some i -> row[i]
        | None -> Null

    let asNum c =
        match c with
        | Int i -> Some(float i)
        | Float x -> Some x
        | _ -> None

    let decimalText c =
        match c with
        | Decimal s -> Some s
        | Int i -> Some(string i)
        | _ -> None

    let out = Array.create rows.Length Null

    for members in parts do
        let ordered =
            List.ofSeq members
            |> List.sortWith (fun (_, a) (_, b) -> DataFrame.compareResolved orderKeys a b)
            |> Array.ofList

        let len = ordered.Length
        let vals = ordered |> Array.map (snd >> valueAt)

        let tiedWithPrev k =
            k > 0
            && DataFrame.compareResolved orderKeys (snd ordered[k - 1]) (snd ordered[k]) = 0

        let outs: Cell[] = Array.create len Null

        match spec.Fn with
        | RowNumber ->
            for k in 0 .. len - 1 do
                outs[k] <- Int(k + 1)
        | Rank
        | DenseRank ->
            let mutable r = 0

            for k in 0 .. len - 1 do
                if not (tiedWithPrev k) then
                    r <- r + 1

                outs[k] <- Int r
        | CompetitionRank ->
            let mutable r = 0

            for k in 0 .. len - 1 do
                if not (tiedWithPrev k) then
                    r <- k + 1

                outs[k] <- Int r
        | NTile b ->
            let small = len / b
            let big = len % b
            let bigRows = big * (small + 1)

            for k in 0 .. len - 1 do
                outs[k] <-
                    if k < bigRows then
                        Int(k / (small + 1) + 1)
                    else
                        Int(big + (k - bigRows) / small + 1)
        | Lag ->
            for k in 1 .. len - 1 do
                outs[k] <- vals[k - 1]
        | Lead ->
            for k in 0 .. len - 2 do
                outs[k] <- vals[k + 1]
        | CumulSum when sourceIsDecimal ->
            let mutable acc = DecimalText.zero

            for k in 0 .. len - 1 do
                match decimalText vals[k] with
                | Some x -> acc <- DecimalText.add acc x |> Option.defaultValue acc
                | None -> ()

                outs[k] <- Decimal acc
        | CumulSum ->
            let mutable acc = 0.0

            for k in 0 .. len - 1 do
                match asNum vals[k] with
                | Some x -> acc <- acc + x
                | None -> ()

                outs[k] <- Float acc
        | RollingMean
        | RollingSum ->
            for k in 0 .. len - 1 do
                if sourceIsDecimal && spec.Fn = RollingSum then
                    let mutable sum = DecimalText.zero
                    let mutable count = 0

                    for j in max 0 (k - 2) .. k do
                        match decimalText vals[j] with
                        | Some x ->
                            sum <- DecimalText.add sum x |> Option.defaultValue sum
                            count <- count + 1
                        | None -> ()

                    outs[k] <- if count = 0 then Null else Decimal sum
                else
                    let mutable sum = 0.0
                    let mutable count = 0

                    for j in max 0 (k - 2) .. k do
                        let x =
                            match vals[j] with
                            | Decimal t -> DecimalText.tryToFloat t
                            | c -> asNum c

                        match x with
                        | Some x ->
                            sum <- sum + x
                            count <- count + 1
                        | None -> ()

                    outs[k] <-
                        if count = 0 then Null
                        elif spec.Fn = RollingSum then Float sum
                        else Float(sum / float count)
        | CumulMax
        | CumulMin ->
            let mutable acc = Null

            for k in 0 .. len - 1 do
                let v = vals[k]

                acc <-
                    match acc, v with
                    | _, Null -> acc
                    | Null, _ -> v
                    | _ ->
                        match refCompareCells acc v with
                        | Some c -> if (spec.Fn = CumulMin) = (c <= 0) then acc else v
                        | None -> acc

                outs[k] <- acc

        // Every answer with the evaluator's one NaN (Phase 404): the bits of a running total that
        // met `-inf + +inf`, or of a carried source NaN, are `Double.NaN`'s on every host and build.
        for k in 0 .. len - 1 do
            out[fst ordered[k]] <- canonicalNaNCell outs[k]

    out

let private windowFns =
    [| RowNumber
       Rank
       DenseRank
       CompetitionRank
       NTile 1
       NTile 3
       Lag
       Lead
       CumulSum
       CumulMax
       CumulMin
       RollingMean
       RollingSum |]

/// The window law over `seeds` under `perturbation`: the frame path's column (and, under `Exact`,
/// the public row form's) is the reference window's, cell for cell and bit for bit.
let private windowLaw (perturbation: DataFrame.Ordering.Perturbation) (seeds: int seq) =
    let failures = ResizeArray<string>()
    let mutable cases = 0

    for seed in seeds do
        let f = orderCase seed
        let rng = System.Random(seed + 11)
        let name j = (List.item j f.Cols).Name

        let spec =
            { PartitionBy = [ for _ in 1 .. rng.Next 3 -> name (rng.Next 5) ]
              OrderBy =
                orderKeysOf rng
                |> List.map (fun (ci, dir) -> name ci, dir)
                |> List.truncate (rng.Next 3)
              Fn = windowFns[rng.Next windowFns.Length]
              Of = name (rng.Next 5)
              // A name the frame does not carry: `w` is one of its columns, and a window onto an
              // existing name is refused (Phase 450).
              As = "out" }

        let rows = Frame.rowsOf f
        let expected = referenceWindow f.Cols rows spec
        let phys = Frame.physical f

        match DataFrame.windowColumnOf perturbation f.Cols (fun ci -> f.Vecs[ci]) phys spec with
        | Error e -> failures.Add(sprintf "seed %d %A: refused %A" seed spec e)
        | Ok(_, column) ->
            cases <- cases + 1
            let got = Array.init rows.Length (DataFrame.windowCellAt column)

            if not (Array.forall2 sameCell got expected) then
                failures.Add(sprintf "seed %d %A: frame path %A, reference %A" seed spec got expected)

            if perturbation = DataFrame.Ordering.Exact then
                match DataFrame.windowStep f.Cols (rows |> Array.map List.ofArray |> List.ofArray) spec with
                | Error e -> failures.Add(sprintf "seed %d %A: the row form refused %A" seed spec e)
                | Ok(_, outRows) ->
                    let column = outRows |> List.map List.last |> Array.ofList

                    if not (Array.forall2 sameCell column expected) then
                        failures.Add(sprintf "seed %d %A: row form %A, reference %A" seed spec column expected)

    List.ofSeq failures, cases

/// Sort the logical rows of a one-column table under `dir` and read the column back.
let private sortedColumn (ty: ColumnType) (cells: Cell list) (dir: SortDir) : Cell list =
    DataFrame.evalPipeline
        [ Transform.sortBy [ "x", dir ] ]
        { Schema = [ Field.create "x" ty ]
          Columns = [ column "x" ty cells ] }
    |> okTable
    |> cellsOf "x"

[<Tests>]
let orderCodeTests =
    testList
        "DataFrame — window and sort under order codes (Phase 324)"
        [ testCase
              "the coded order is the stable sort's, packed and as a tuple, and codes tie exactly where the comparator does"
          <| fun _ ->
              let failures, coded, boxed, packed =
                  orderingLaw DataFrame.Ordering.Exact (seq { 0..2999 })

              Expect.isEmpty failures "the coded order is the reference order"
              // Not vacuous: most cases are coded, some keep the comparator (a cell outside its type),
              // and the packed path is the common one.
              Expect.isGreaterThan coded 1500 "the law codes most cases"
              Expect.isGreaterThan boxed 100 "the law reaches the comparator path"
              Expect.isGreaterThan packed 1500 "the law reaches the packed path"

          testCase "the ordering law is red against a reversed tie-break"
          <| fun _ ->
              let failures, _, _, _ =
                  orderingLaw DataFrame.Ordering.TieBreakReversed (seq { 0..2999 })

              Expect.isNonEmpty failures "the law finds the reversed tie-break"

          testCase "every window function over the frame path and the row form is the reference window, bit for bit"
          <| fun _ ->
              let failures, cases = windowLaw DataFrame.Ordering.Exact (seq { 0..2999 })
              Expect.isEmpty failures "the window is the reference window"
              Expect.isGreaterThan cases 2900 "the law answers"

          testCase "the window law is red against a reversed tie-break"
          <| fun _ ->
              let failures, _ = windowLaw DataFrame.Ordering.TieBreakReversed (seq { 0..2999 })
              Expect.isNonEmpty failures "the law finds the reversed tie-break"

          // Phase 404 — the go-red vector. A running total meeting `-inf + +inf` answers the
          // hardware's default NaN (sign clear on Arm64, set on x64), and a NaN meeting a NaN may
          // answer either operand's, which an optimising JIT is free to commute: the Release build of
          // the scan answered one sign and the Debug build the other. Red on that code; the evaluator
          // now emits one NaN, `Double.NaN`'s bits, in every build and on every host.
          testCase "a running total meeting -inf + +inf answers Double.NaN's bits, frame path and row form"
          <| fun _ ->
              let canonical = System.BitConverter.DoubleToInt64Bits System.Double.NaN
              // A NaN whose sign bit is CLEAR — Arm64's default NaN, and not `Double.NaN`'s pattern.
              let clearNaN = System.BitConverter.Int64BitsToDouble 0x7FF8000000000000L

              let t =
                  tbl
                      [ Field.create "k" IntType; Field.create "x" FloatType ]
                      [ column "k" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5 ]
                        column "x" FloatType [ Float -infinity; Float infinity; Float 1.5; Float nan; Float clearNaN ] ]

              let spec fn =
                  { PartitionBy = []
                    OrderBy = [ "k", Asc ]
                    Fn = fn
                    Of = "x"
                    As = "w" }

              let bitsOf (cells: Cell list) =
                  cells
                  |> List.map (fun c ->
                      match c with
                      | Float x -> Some(System.BitConverter.DoubleToInt64Bits x)
                      | _ -> None)

              let frame fn =
                  DataFrame.evalPipeline [ Window(spec fn) ] t |> okTable |> cellsOf "w" |> bitsOf

              let rows fn =
                  let input =
                      List.init 5 (fun i -> t.Columns |> List.map (fun c -> List.item i (Column.toCells c)))

                  match DataFrame.windowStep t.Schema input (spec fn) with
                  | Ok(_, out) -> out |> List.map List.last |> bitsOf
                  | Error e -> failtestf "the row form refused %A" e

              let ninf = System.BitConverter.DoubleToInt64Bits -infinity

              for label, got in [ "frame path", frame CumulSum; "row form", rows CumulSum ] do
                  Expect.equal
                      got
                      [ Some ninf; Some canonical; Some canonical; Some canonical; Some canonical ]
                      (sprintf "CumulSum (%s): -inf, then Double.NaN's bits from the row that met +inf" label)

              // A carried NaN leaves canonical too: `Lag` hands on the clear-signed source NaN.
              Expect.equal
                  (frame Lag |> List.last)
                  (Some canonical)
                  "Lag carries the clear-signed NaN out as Double.NaN's bits"

          testCase "a GroupBy aggregate meeting -inf + +inf or a clear-signed NaN answers Double.NaN's bits"
          <| fun _ ->
              let canonical = System.BitConverter.DoubleToInt64Bits System.Double.NaN
              let clearNaN = System.BitConverter.Int64BitsToDouble 0x7FF8000000000000L

              let t =
                  tbl
                      [ Field.create "g" IntType; Field.create "x" FloatType ]
                      [ column "g" IntType [ Int 1; Int 1; Int 2; Int 3 ]
                        column "x" FloatType [ Float -infinity; Float infinity; Float clearNaN; Float clearNaN ] ]

              let aggs =
                  [ for fn in [ Sum; Mean; Min; Max; First; Last; Median ] ->
                        { Name = sprintf "%A" fn
                          Fn = fn
                          Of = "x"
                          Weight = None } ]

              let out = DataFrame.evalPipeline [ GroupBy([ "g" ], aggs) ] t |> okTable

              let nans =
                  [ for a in aggs do
                        for c in cellsOf a.Name out do
                            match c with
                            | Float x when System.Double.IsNaN x ->
                                yield a.Name, System.BitConverter.DoubleToInt64Bits x
                            | _ -> () ]

              for name, bits in nans do
                  Expect.equal bits canonical (sprintf "%s answers Double.NaN's bits" name)

              // Not vacuous: group 1's Sum and Mean met -inf + +inf, and groups 2 and 3 hold a NaN
              // that every one of the seven carries or folds.
              Expect.isGreaterThanOrEqual nans.Length 16 "the vector reaches NaN answers"

              // The public adapter the incremental seam recomputes groups through answers the same.
              match DataFrame.aggregateCells Sum FloatType [ Float -infinity; Float infinity ] with
              | Ok(Float x) -> Expect.equal (System.BitConverter.DoubleToInt64Bits x) canonical "aggregateCells Sum"
              | other -> failtestf "aggregateCells Sum answered %A" other

          // Phase 404 — the same rule over an expression's answer. `-inf + +inf` and `0 * inf` answer
          // the hardware's default NaN, a source NaN of either sign is carried by `Col` and by an
          // addition, and a NaN meeting a NaN answers either operand's; every one leaves the evaluator
          // as `Double.NaN`'s bits — the compiled frame path, the row form and the incremental
          // refresh alike, so the three cannot disagree.
          testCase "a Derive producing NaNs of both signs answers Double.NaN's bits, compiled, row form and refresh"
          <| fun _ ->
              let canonical = System.BitConverter.DoubleToInt64Bits System.Double.NaN
              let clearNaN = System.BitConverter.Int64BitsToDouble 0x7FF8000000000000L
              let setNaN = System.BitConverter.Int64BitsToDouble 0xFFF8000000000001L

              let schema =
                  [ Field.create "id" IntType
                    Field.create "a" FloatType
                    Field.create "b" FloatType
                    Field.create "c" FloatType
                    Field.create "d" FloatType ]

              let tableOf (rows: Cell list list) =
                  tbl
                      schema
                      (schema
                       |> List.mapi (fun j f -> column f.Name f.Type (rows |> List.map (List.item j))))

              let row i =
                  [ Int i; Float -infinity; Float infinity; Float clearNaN; Float setNaN ]

              let before = tableOf [ for i in 1..4 -> row i ]
              // One row changed, one added: the refresh re-evaluates rows in place and keeps the rest.
              let after =
                  tableOf (
                      [ for i in 1..4 ->
                            if i = 2 then
                                [ Int 2; Float -infinity; Float infinity; Float setNaN; Float clearNaN ]
                            else
                                row i ]
                      @ [ row 5 ]
                  )

              let derived =
                  [ "s", col "a" .+ col "b"
                    "m", litFloat 0.0 .* col "b"
                    "c1", col "c" .+ litFloat 1.0
                    "cc", col "c"
                    "dc", col "d" .+ col "c"
                    "cd", col "c" .+ col "d" ]

              let pipeline = derived |> List.map Derive

              let nanBits (t: Table) =
                  [ for name, _ in derived do
                        for c in cellsOf name t do
                            match c with
                            | Float x when System.Double.IsNaN x -> yield name, System.BitConverter.DoubleToInt64Bits x
                            | Float x -> failtestf "%s answered %f, not a NaN" name x
                            | other -> failtestf "%s answered %A" name other ]

              let full = DataFrame.evalPipeline pipeline after |> okTable

              let refreshed =
                  let idw = RowIdentity.byColumn "id"

                  match Incremental.prime DataFrame.noResolve Map.empty idw pipeline before with
                  | Error e -> failtestf "prime refused %A" e
                  | Ok state ->
                      match Delta.diff idw before after with
                      | Error e -> failtestf "diff refused %A" e
                      | Ok delta ->
                          match Incremental.refresh DataFrame.noResolve Map.empty idw pipeline state delta after with
                          | Ok s -> Incremental.result s
                          | Error e -> failtestf "refresh refused %A" e

              let rowForm =
                  [ for name, e in derived do
                        for r in 0..4 ->
                            let cells = after.Columns |> List.map (fun c -> List.item r (Column.toCells c))

                            match DataFrame.evalExprInRow Map.empty after.Schema cells e with
                            | Ok(Float x) -> name, System.BitConverter.DoubleToInt64Bits x
                            | other -> failtestf "row form %s answered %A" name other ]

              for label, bits in
                  [ "compiled frame path", nanBits full
                    "incremental refresh", nanBits refreshed
                    "row form", rowForm ] do
                  Expect.hasLength bits 30 (sprintf "%s: six derived NaN columns over five rows" label)

                  for name, b in bits do
                      Expect.equal b canonical (sprintf "%s: %s answers Double.NaN's bits" label name)

          testCase "sort, sort > limit and the coded order agree over the generated cases"
          <| fun _ ->
              // `evalSort` and the top-n (planned from a sort then a limit) through the evaluator, over
              // every coded case, against the reference order read through the selection.
              let mutable checkedCases = 0

              for seed in 0..999 do
                  let f = orderCase seed
                  let rng = System.Random(seed + 7)
                  let keys = orderKeysOf rng
                  let rows = Frame.rowsOf f
                  // Compared as tokens: a `NaN` cell is not structurally equal to itself.
                  let tokens (row: Cell[]) =
                      row |> Array.map Cell.token |> Array.toList

                  let expected = referenceOrder rows keys |> List.map (fun i -> tokens rows[i])
                  let by = keys |> List.map (fun (ci, dir) -> (List.item ci f.Cols).Name, dir)
                  let t = Frame.toTable f
                  let keyVecs = keys |> List.map (fun (ci, dir) -> f.Vecs[ci], dir) |> List.toArray

                  match DataFrame.Ordering.codesAll keyVecs (Frame.physical f) with
                  | ValueNone -> ()
                  | ValueSome _ ->
                      checkedCases <- checkedCases + 1

                      let rowsOf (t: Table) =
                          Frame.rowsOf (Frame.ofTable t) |> Array.toList |> List.map tokens

                      let sorted = DataFrame.evalPipeline [ Transform.sortBy by ] t |> okTable
                      Expect.equal (rowsOf sorted) expected (sprintf "seed %d sort" seed)
                      let n = rng.Next 5
                      let off = rng.Next 3

                      let top =
                          DataFrame.evalPipeline [ Transform.sortBy by; Transform.limit n off ] t
                          |> okTable

                      Expect.equal
                          (rowsOf top)
                          (expected |> List.skip (min off expected.Length) |> List.truncate n)
                          (sprintf "seed %d sort > limit %d %d" seed n off)

              Expect.isGreaterThan checkedCases 400 "the sample reaches coded sorts"

          testCase "nulls sort last in both directions; NaN is the greatest float, so first descending"
          <| fun _ ->
              let xs =
                  [ Float 1.0
                    Null
                    Float nan
                    Float -0.0
                    Float 0.0
                    Float -infinity
                    Null
                    Float nan ]

              Expect.equal
                  (sortedColumn FloatType xs Asc |> List.map Cell.token)
                  ([ Float -infinity
                     Float -0.0
                     Float 0.0
                     Float 1.0
                     Float nan
                     Float nan
                     Null
                     Null ]
                   |> List.map Cell.token)
                  "ascending: -0.0 and 0.0 tie and keep their order; NaN after every value; nulls last"

              Expect.equal
                  (sortedColumn FloatType xs Desc |> List.map Cell.token)
                  ([ Float nan
                     Float nan
                     Float 1.0
                     Float -0.0
                     Float 0.0
                     Float -infinity
                     Null
                     Null ]
                   |> List.map Cell.token)
                  "descending: NaN first; the tied zeros still in frame order; nulls still last"

              Expect.equal
                  (sortedColumn StringType [ Str "b"; Null; Str "B"; Str "a"; Str "" ] Desc)
                  [ Str "b"; Str "a"; Str "B"; Str ""; Null ]
                  "strings ordinal, descending, null last"

              Expect.equal
                  (sortedColumn IntType [ Int System.Int32.MaxValue; Null; Int System.Int32.MinValue; Int 0 ] Desc)
                  [ Int System.Int32.MaxValue; Int 0; Int System.Int32.MinValue; Null ]
                  "an int key spanning int32 is ranked, not offset"

          testCase "a multi-key window over duplicate keys numbers ties in frame order, per partition"
          <| fun _ ->
              let t =
                  tbl
                      [ Field.create "p" StringType
                        Field.create "a" IntType
                        Field.create "b" StringType ]
                      [ column "p" StringType [ Str "x"; Str "y"; Str "x"; Str "x"; Null; Str "x"; Null ]
                        column "a" IntType [ Int 1; Int 1; Int 2; Int 1; Int 3; Null; Int 3 ]
                        column "b" StringType [ Str "q"; Str "q"; Str "q"; Str "q"; Null; Str "r"; Null ] ]

              let rows =
                  DataFrame.evalPipeline
                      [ Window
                            { PartitionBy = [ "p" ]
                              OrderBy = [ "a", Desc; "b", Asc ]
                              Fn = RowNumber
                              Of = "a"
                              As = "rn" } ]
                      t
                  |> okTable
                  |> cellsOf "rn"

              // Partition x: rows 0, 2, 3, 5 — a desc puts 2 first, then the tied 0 and 3 in frame
              // order, then 5 (a null `a`, last whatever the direction). Partition y: row 1. The null
              // partition: rows 4 and 6, tied on every key, in frame order.
              Expect.equal rows [ Int 2; Int 1; Int 1; Int 3; Int 1; Int 4; Int 2 ] "row numbers" ]

// ---- Phase 325: the typed row hasher, held to the two relations row by row ----
//
// Every keyed verb now hashes through one typed row hasher (`RowHash`): codes read from the typed
// vectors, a boxed column through its cells. These laws hold each verb to an ORACLE written row by
// row over the table's cells with the public statement of its relation — `joinKeysMatch` (`cellEq`
// pairwise) for the join and the pivot's on-value match, `rowTokenString` (the token) for
// `Distinct`, `Intersect`, `Except`, `GroupBy` and the pivot's index groups — over key columns drawn
// so that the vectors are of every kind (int, float, string, date, decimal, and boxed columns mixing
// `Int` with `Float` or one string under two tags), holding `Int 1` beside `Float 1.0`, both zeroes,
// `NaN` and `Null`, on one side or two. The relations differ on purpose (`Int 1` matches `Float 1.0`
// in a join and is a different value to `Distinct`), so a hasher that swapped them — or that keyed
// `Int 1` apart from `Float 1.0` in the join — fails here.

/// The key column kinds the draw mixes: each a declared type and the cells it may hold. The first
/// six pack typed; the last three hold cells outside one carrier and stay boxed. The far-apart ints
/// meet a side whose ints are close together, so a value outside a direct table's range is probed.
let private rowHashKinds: (string * ColumnType * Cell[]) list =
    [ "int", IntType, [| Int -1; Int 0; Int 1; Int 2; Null |]
      "int, far apart", IntType, [| Int System.Int32.MinValue; Int 1; Int System.Int32.MaxValue; Null |]
      "float", FloatType, [| Float -1.0; Float 0.0; Float -0.0; Float 1.0; Float 1.5; Float nan; Null |]
      "string", StringType, [| Str "a"; Str "b"; Str "1"; Null |]
      "date", DateType, [| Date "a"; Date "b"; Null |]
      "decimal", DecimalType, [| Decimal "1.50"; Decimal "1.5"; Decimal "2"; Null |]
      "int+float", FloatType, [| Int 1; Float 1.0; Int 0; Float -0.0; Float nan; Float 2.0; Null |]
      "string+date", StringType, [| Str "a"; Date "a"; Str "b"; Null |]
      "number+decimal", DecimalType, [| Int 1; Float 1.0; Decimal "1"; Decimal "1.0"; Null |] ]

/// The kinds a date, a timestamp and a decimal are coded by VALUE in (D61), drawn against each other:
/// canonical dates, typed and boxed beside a text that is not one; one set of instants in two units,
/// so a millisecond column meets a microsecond one; decimals at two scales, so `1.50` at scale 2 meets
/// `1.5` and `1` at scale 0 meets `1.00`, with both zeroes; and decimals past the scaled width, which
/// keep their text codes beside the same values written short. Since D62 an instant with a sub-microsecond
/// digit keeps a key of its own beside the microsecond ones (the nanosecond kind), and a decimal column that
/// builds the direct table at one scale meets columns at a finer scale, some exact there and some not (the
/// scale-3 kind), values far outside its range (the far-apart kind), and a table at scale 2 that coarser
/// values are scaled up into (the close kind: a direct table needs a range under 1,024 at its scale here).
let private rowHashValueKinds: (string * ColumnType * Cell[]) list =
    let ts = "2020-01-01T00:00:00"

    [ "date, canonical", DateType, [| Date "2020-01-01"; Date "2020-01-02"; Date "1970-01-01"; Null |]
      "date, canonical and not", DateType, [| Date "2020-01-01"; Date "a"; Date "1970-01-01"; Null |]
      "string+date, canonical", StringType, [| Str "2020-01-01"; Date "2020-01-01"; Null |]
      "timestamp, ms",
      TimestampType TimeUnit.Milliseconds,
      [| Timestamp(ts + "Z"); Timestamp(ts + ".5Z"); Timestamp(ts + ".123Z"); Null |]
      "timestamp, us",
      TimestampType TimeUnit.Microseconds,
      [| Timestamp(ts + "Z")
         Timestamp(ts + ".5Z")
         Timestamp(ts + ".000001Z")
         Null |]
      "timestamp, ns",
      TimestampType TimeUnit.Nanoseconds,
      [| Timestamp(ts + "Z")
         Timestamp(ts + ".5Z")
         Timestamp(ts + ".000000001Z")
         Timestamp(ts + ".000001Z")
         Null |]
      "string+timestamp", StringType, [| Str(ts + "Z"); Timestamp(ts + "Z"); Timestamp(ts + ".5Z"); Null |]
      "decimal, scale 2",
      DecimalType,
      [| Decimal "1.50"
         Decimal "1.25"
         Decimal "0.00"
         Decimal "-1.5"
         Decimal "100"
         Null |]
      "decimal, scale 0", DecimalType, [| Decimal "1"; Decimal "100"; Decimal "0"; Decimal "-0"; Decimal "-2"; Null |]
      "decimal, scale 2, close",
      DecimalType,
      [| Decimal "1.50"
         Decimal "1.25"
         Decimal "0.05"
         Decimal "-1.00"
         Decimal "-0.00"
         Null |]
      "decimal, scale 3",
      DecimalType,
      [| Decimal "1.005"
         Decimal "1.500"
         Decimal "0.010"
         Decimal "-1.5"
         Decimal "100"
         Null |]
      "decimal, far apart", DecimalType, [| Decimal "0.01"; Decimal "123456789.5"; Decimal "-5"; Decimal "1.5"; Null |]
      "decimal, past the width",
      DecimalType,
      [| Decimal "1.5"
         Decimal "1234567890123456.5"
         Decimal "100.0000000000000"
         Null |] ]

/// A seeded draw: `next bound` in `[0, bound)`.
let private rowHashRng (seed: int) : int -> int =
    let mutable state = uint32 seed

    fun bound ->
        state <- state * 1664525u + 1013904223u
        int ((state >>> 8) % uint32 bound)

/// A table of `rows` rows: key columns `k0 .. k(n-1)` of the given kinds, and a payload `v` (the
/// row's ordinal plus `offset`, so every output row says which input row it came from).
let private rowHashTable
    (next: int -> int)
    (kinds: (string * ColumnType * Cell[]) list)
    (rows: int)
    (offset: int)
    : Table =
    let keys =
        kinds
        |> List.mapi (fun j (_, ty, pool) ->
            let name = "k" + string j
            name, ty, [ for _ in 1..rows -> pool[next pool.Length] ])

    { Schema =
        (keys |> List.map (fun (n, ty, _) -> Field.create n ty))
        @ [ Field.create "v" IntType ]
      Columns =
        (keys |> List.map (fun (n, ty, cells) -> column n ty cells))
        @ [ column "v" IntType [ for i in 0 .. rows - 1 -> Int(i + offset) ] ] }

/// A table's rows, cell by cell, in schema order.
let private rowHashRows (t: Table) : Cell list list =
    let cols = t.Schema |> List.map (fun f -> cellsOf f.Name t)
    let n = Table.rowCount t
    [ for i in 0 .. n - 1 -> cols |> List.map (fun c -> List.item i c) ]

/// The table `rows` builds under `schema`.
let private rowHashOf (schema: Schema) (rows: Cell list list) : Table =
    tbl
        schema
        (schema
         |> List.mapi (fun j f -> column f.Name f.Type (rows |> List.map (List.item j))))

/// A table rendered exactly, column by column (`exactCell`).
let private rowHashRender (t: Table) =
    t.Columns
    |> List.map (fun c -> c.Name, (Column.toCells c) |> List.map exactCell)

/// The join a nested loop computes: `cellEq` pairwise on the key (`joinKeysMatch`), left order,
/// each left row's matches in right order, right-only rows after every left-side row.
let private oracleJoin (left: Table) (right: Table) (on: (string * string) list) (how: JoinKind) : Table =
    let li =
        on
        |> List.map (fun (l, _) -> left.Schema |> List.findIndex (fun f -> f.Name = l))

    let ri =
        on
        |> List.map (fun (_, r) -> right.Schema |> List.findIndex (fun f -> f.Name = r))

    let lrows = rowHashRows left
    let rrows = rowHashRows right

    let keyOf (idx: int list) (row: Cell list) =
        idx |> List.map (fun i -> List.item i row)

    let matches (l: Cell list) (r: Cell list) =
        DataFrame.joinKeysMatch (keyOf li l) (keyOf ri r)

    match how with
    | Semi
    | Anti ->
        lrows
        |> List.filter (fun l -> (rrows |> List.exists (matches l)) = (how = Semi))
        |> rowHashOf left.Schema
    | Inner
    | Left
    | Right
    | Outer ->
        // Phase 411's naming, written out row by row: a colliding right name takes the first of
        // `_right`, `_right_2`, … that no output column already carries, in right column order.
        let leftNames = left.Schema |> List.map (fun (f: Field) -> f.Name)

        let outNames =
            ResizeArray<string>(leftNames @ (right.Schema |> List.map (fun f -> f.Name)))

        let outRight =
            right.Schema
            |> List.map (fun f ->
                if List.contains f.Name leftNames then
                    let name =
                        Seq.initInfinite (fun i ->
                            if i = 0 then
                                f.Name + "_right"
                            else
                                $"{f.Name}_right_{i + 1}")
                        |> Seq.find (fun n -> not (outNames.Contains n))

                    outNames.Add name
                    Fields.rename name f
                else
                    f)

        let lnulls = left.Schema |> List.map (fun _ -> Null)
        let rnulls = right.Schema |> List.map (fun _ -> Null)

        let fromLeft =
            [ for l in lrows do
                  let ms = rrows |> List.filter (matches l)

                  if List.isEmpty ms then
                      if how = Left || how = Outer then
                          yield l @ rnulls
                  else
                      for r in ms -> l @ r ]

        let rightOnly =
            if how = Right || how = Outer then
                [ for r in rrows do
                      if not (lrows |> List.exists (fun l -> matches l r)) then
                          yield lnulls @ r ]
            else
                []

        rowHashOf (left.Schema @ outRight) (fromLeft @ rightOnly)

/// `Intersect` / `Except` row by row: the left rows whose token is (or is not) among the right's.
let private oracleSetOp (keep: bool) (left: Table) (right: Table) : Table =
    let rightTokens =
        rowHashRows right |> List.map DataFrame.rowTokenString |> Set.ofList

    rowHashRows left
    |> List.filter (fun r -> Set.contains (DataFrame.rowTokenString r) rightTokens = keep)
    |> rowHashOf left.Schema

/// `Distinct` row by row: each token's first row.
let private oracleDistinct (t: Table) : Table =
    rowHashRows t
    |> List.fold
        (fun (seen, acc) r ->
            let tok = DataFrame.rowTokenString r

            if Set.contains tok seen then
                seen, acc
            else
                Set.add tok seen, r :: acc)
        (Set.empty, [])
    |> snd
    |> List.rev
    |> rowHashOf t.Schema

/// Rows grouped by the token of the cells at `idx`, groups in first-appearance order, each with its
/// first row's key cells and its rows in frame order.
let private oracleGroups (idx: int list) (rows: Cell list list) : (Cell list * Cell list list) list =
    let keyOf (r: Cell list) =
        idx |> List.map (fun i -> List.item i r)

    rows
    |> List.fold
        (fun (order: string list, groups: Map<string, Cell list * Cell list list>) r ->
            let tok = DataFrame.rowTokenString (keyOf r)

            match Map.tryFind tok groups with
            | Some(k, rs) -> order, Map.add tok (k, rs @ [ r ]) groups
            | None -> order @ [ tok ], Map.add tok (keyOf r, [ r ]) groups)
        ([], Map.empty)
    |> fun (order, groups) -> order |> List.map (fun t -> Map.find t groups)

/// `GroupBy keys` with a `Count` and a `Sum` of `v`, row by row.
let private oracleGroupBy (t: Table) (keys: string list) : Table =
    let idx =
        keys |> List.map (fun k -> t.Schema |> List.findIndex (fun f -> f.Name = k))

    let vi = t.Schema |> List.findIndex (fun f -> f.Name = "v")

    let agg fn cells =
        DataFrame.aggregateCells fn IntType cells
        |> Result.defaultWith (fun _ -> failtest "agg")

    oracleGroups idx (rowHashRows t)
    |> List.map (fun (k, rs) ->
        let vs = rs |> List.map (List.item vi)
        k @ [ agg Count vs; agg Sum vs ])
    |> rowHashOf (
        (keys
         |> List.map (fun k -> Field.create k (t.Schema |> List.find (fun f -> f.Name = k) |> _.Type)))
        @ [ Field.create "n" (DataFrame.aggregateType Count IntType)
            Field.create "s" (DataFrame.aggregateType Sum IntType) ]
    )

/// The per-pair pivot scan: index groups by token, on-values the distinct present cells sorted by
/// `cellString`, and each (group, on-value) the `Sum` of the group's `v` over the rows whose on cell
/// `cellEq`-matches the on-value.
let private oraclePivot (t: Table) (index: string list) (on: string) : Table =
    let pos name =
        t.Schema |> List.findIndex (fun f -> f.Name = name)

    let idx = index |> List.map pos
    let oi = pos on
    let vi = pos "v"
    let rows = rowHashRows t

    // Phase 468 (D35): on-values of one text that `cellEq` equates are one column.
    let onValues =
        rows
        |> List.map (List.item oi)
        |> List.filter (fun c -> not (Cell.isNull c))
        |> List.distinct
        |> List.sortBy DataFrame.cellString
        |> List.fold
            (fun kept ov ->
                if
                    kept
                    |> List.exists (fun k ->
                        DataFrame.cellString k = DataFrame.cellString ov
                        && DataFrame.joinKeysMatch [ k ] [ ov ])
                then
                    kept
                else
                    kept @ [ ov ])
            []

    let agg cells =
        DataFrame.aggregateCells Sum IntType cells
        |> Result.defaultWith (fun _ -> failtest "agg")

    oracleGroups idx rows
    |> List.map (fun (k, rs) ->
        k
        @ (onValues
           |> List.map (fun ov ->
               rs
               |> List.filter (fun r -> DataFrame.joinKeysMatch [ List.item oi r ] [ ov ])
               |> List.map (List.item vi)
               |> agg)))
    |> rowHashOf (
        (index
         |> List.map (fun n -> Field.create n (t.Schema |> List.find (fun f -> f.Name = n) |> _.Type)))
        @ (onValues
           |> List.map (fun ov -> Field.create (DataFrame.cellString ov) (DataFrame.aggregateType Sum IntType)))
    )

/// The draws every law below runs: seeded kinds for one or two key columns on each side, sizes
/// from 0 to 24 rows, so empty sides, all-null keys and heavy duplication all occur.
let private rowHashCasesOver (kinds: (string * ColumnType * Cell[]) list) (seed: int) (count: int) =
    let next = rowHashRng seed
    let kinds = List.toArray kinds

    [ for c in 1..count ->
          let width = 1 + next 2
          let lk = List.init width (fun _ -> kinds[next kinds.Length])
          let rk = List.init width (fun _ -> kinds[next kinds.Length])
          c, lk, rk, rowHashTable next lk (next 25) 0, rowHashTable next rk (next 25) 1000 ]

/// The draws over every kind, then as many over the value-coded kinds alone, numbered after them.
let private rowHashCases (seed: int) (count: int) =
    rowHashCasesOver rowHashKinds seed count
    @ (rowHashCasesOver rowHashValueKinds (seed + 1000) count
       |> List.map (fun (c, lk, rk, l, r) -> count + c, lk, rk, l, r))

let private kindNames (ks: (string * ColumnType * Cell[]) list) =
    ks |> List.map (fun (n, _, _) -> n) |> String.concat ","

[<Tests>]
let typedRowHashTests =
    testList
        "DataFrame.TypedRowHash"
        [ // D65: a key column coded across threads, each range by a coder of its own and the ranges
          // merged in row order, answers the codes the sequential coder does: in both relations, on
          // the side that opens codes and on the side that only looks them up, one key column and
          // two, under a selection. Pools of a few values take the merge; pools of thousands make the
          // first coder go on alone.
          testCase "a key column coded across threads answers the sequential codes and slots, in both relations"
          <| fun _ ->
              let next = rowHashRng 65

              let many =
                  [ "int, thousands", IntType, Array.init 5000 (fun i -> Int(i * 7 - 9000))
                    "string, thousands", StringType, Array.init 5000 (fun i -> Str("s" + string i)) ]

              for name, ty, pool in rowHashKinds @ rowHashValueKinds @ many do
                  for rows in [ 0; 1; 5; 300; 3000 ] do
                      let column () =
                          (Frame.ofTable (rowHashTable next [ name, ty, pool ] rows 0)).Vecs[0]

                      let v = column ()
                      let other = column ()
                      // About four rows in five, ascending.
                      let phys =
                          [| for i in 0 .. rows - 1 do
                                 if next 5 > 0 then
                                     i |]

                      let what = sprintf "%s, %d rows" name rows

                      let oneSlots, oneFirst = DataFrame.RowHash.slotsWith Kernels.portable [| v |] phys

                      let twoSlots, twoFirst =
                          DataFrame.RowHash.slotsWith Kernels.portable [| v; other |] phys

                      for kname, k in parallelMembers do
                          let slots, first = DataFrame.RowHash.slotsWith k [| v |] phys
                          Expect.equal slots oneSlots (sprintf "%s, %s: one key's slots" kname what)

                          Expect.equal
                              (List.ofSeq first)
                              (List.ofSeq oneFirst)
                              (sprintf "%s, %s: its first rows" kname what)

                          let slots, first = DataFrame.RowHash.slotsWith k [| v; other |] phys
                          Expect.equal slots twoSlots (sprintf "%s, %s: two keys' slots" kname what)

                          Expect.equal
                              (List.ofSeq first)
                              (List.ofSeq twoFirst)
                              (sprintf "%s, %s: their first rows" kname what)

                          for cellEq in [ false; true ] do
                              let c0 = DataFrame.RowHash.coder cellEq
                              let built0 = DataFrame.RowHash.codesOf c0 v phys true
                              let probed0 = DataFrame.RowHash.codesOf c0 other phys false
                              let built, count, coded = DataFrame.RowHash.buildAcross k cellEq v phys
                              let how = sprintf "%s, %s, cellEq %b" kname what cellEq
                              Expect.equal built built0 (how + ": the opened codes")
                              Expect.equal count c0.Count (how + ": as many codes")

                              Expect.equal
                                  (DataFrame.RowHash.lookUp k coded other phys)
                                  probed0
                                  (how + ": the looked-up codes")

          testCase "every join kind equals the nested loop over cellEq, across key kinds, NaN, -0.0 and Null"
          <| fun _ ->
              for c, lk, rk, left, right in rowHashCases 3251 400 do
                  let on = lk |> List.mapi (fun j _ -> "k" + string j, "k" + string j)

                  for how in [ Inner; Left; Right; Outer; Semi; Anti ] do
                      let actual =
                          DataFrame.evalPipeline [ Join(Embedded right, on, how) ] left |> okTable

                      Expect.equal
                          (rowHashRender actual)
                          (rowHashRender (oracleJoin left right on how))
                          (sprintf
                              "case %d, %A join, left keys [%s], right keys [%s]"
                              c
                              how
                              (kindNames lk)
                              (kindNames rk))

          testCase "a join keys Int 1 to Float 1.0 and NaN to NaN, and no Null to anything"
          <| fun _ ->
              // The relation's edges in one fixture, typed on both sides (an int vector against a
              // float vector) and boxed on one: a hasher that keys the int arm apart from the float
              // arm drops the first two matches.
              let left =
                  tbl
                      [ Field.create "k" IntType; Field.create "v" IntType ]
                      [ column "k" IntType [ Int 1; Int 0; Null; Int 2 ]
                        column "v" IntType [ Int 1; Int 2; Int 3; Int 4 ] ]

              let right =
                  tbl
                      [ Field.create "k" FloatType; Field.create "w" IntType ]
                      [ column "k" FloatType [ Float 1.0; Float -0.0; Null; Float nan ]
                        column "w" IntType [ Int 10; Int 20; Int 30; Int 40 ] ]

              let inner =
                  DataFrame.evalPipeline [ Join(Embedded right, [ "k", "k" ], Inner) ] left
                  |> okTable

              Expect.equal
                  (cellsOf "v" inner)
                  [ Int 1; Int 2 ]
                  "Int 1 meets Float 1.0, Int 0 meets -0.0, Null meets nothing"

              Expect.equal (cellsOf "w" inner) [ Int 10; Int 20 ] "the right rows matched"

              let nanSide =
                  tbl
                      [ Field.create "k" FloatType; Field.create "v" IntType ]
                      [ column "k" FloatType [ Float nan; Null ]
                        column "v" IntType [ Int 1; Int 2 ] ]

              let nanJoin =
                  DataFrame.evalPipeline [ Join(Embedded right, [ "k", "k" ], Inner) ] nanSide
                  |> okTable

              Expect.equal (cellsOf "w" nanJoin) [ Int 40 ] "NaN meets NaN; Null meets nothing, not even Null"

          testCase "Intersect, Except and Distinct equal the token relation row by row"
          <| fun _ ->
              for c, lk, _, left, right0 in rowHashCases 3252 400 do
                  // The set operations need the left's column names: the other side is drawn over the
                  // SAME key kinds half the time and over others the rest, renamed to match.
                  let right =
                      { right0 with
                          Schema =
                              right0.Schema
                              |> List.mapi (fun j f -> Fields.rename (List.item j left.Schema).Name f)
                          Columns =
                              right0.Columns
                              |> List.mapi (fun j cl ->
                                  { cl with
                                      Name = (List.item j left.Schema).Name }) }

                  if List.length right.Schema = List.length left.Schema then
                      // Overlap: the left's own rows, appended to the right, so membership is reached.
                      let right =
                          rowHashOf right.Schema (rowHashRows right @ (rowHashRows left |> List.truncate 5))

                      for keep, verb in [ true, Intersect(Embedded right); false, Except(Embedded right) ] do
                          let actual = DataFrame.evalPipeline [ verb ] left |> okTable

                          Expect.equal
                              (rowHashRender actual)
                              (rowHashRender (oracleSetOp keep left right))
                              (sprintf
                                  "case %d, %s, keys [%s]"
                                  c
                                  (if keep then "intersect" else "except")
                                  (kindNames lk))

                  let keysOnly =
                      Project(
                          left.Schema
                          |> List.filter (fun f -> f.Name <> "v")
                          |> List.map (fun f -> f.Name, f.Name)
                      )

                  let projected = DataFrame.evalPipeline [ keysOnly ] left |> okTable

                  Expect.equal
                      (rowHashRender (DataFrame.evalPipeline [ Distinct ] projected |> okTable))
                      (rowHashRender (oracleDistinct projected))
                      (sprintf "case %d, distinct, keys [%s]" c (kindNames lk))

          testCase "GroupBy and Pivot partition by the token and match on-values by cellEq, row by row"
          <| fun _ ->
              for c, lk, rk, left, right in rowHashCases 3253 300 do
                  let keys = lk |> List.mapi (fun j _ -> "k" + string j)

                  Expect.equal
                      (rowHashRender (
                          DataFrame.evalPipeline
                              [ GroupBy(
                                    keys,
                                    [ { Name = "n"
                                        Fn = Count
                                        Of = "v"
                                        Weight = None }
                                      { Name = "s"
                                        Fn = Sum
                                        Of = "v"
                                        Weight = None } ]
                                ) ]
                              left
                          |> okTable
                      ))
                      (rowHashRender (oracleGroupBy left keys))
                      (sprintf "case %d, group by [%s]" c (kindNames lk))

                  // The pivot: the left's keys as the index, a column of the right's first kind as
                  // the on column (so on-values mix kinds the index does not).
                  let onCol =
                      Column.toCells (List.head right.Columns) |> List.truncate (Table.rowCount left)

                  let onCells = onCol @ List.replicate (Table.rowCount left - List.length onCol) Null

                  let _, onTy, _ = List.head rk

                  let pivotSrc =
                      { left with
                          Schema = left.Schema @ [ Field.create "o" (onTy) ]
                          Columns = left.Columns @ [ column "o" onTy onCells ] }

                  Expect.equal
                      (rowHashRender (
                          DataFrame.evalPipeline
                              [ Pivot
                                    { Index = keys
                                      On = "o"
                                      Values = "v"
                                      Agg = Sum } ]
                              pivotSrc
                          |> okTable
                      ))
                      (rowHashRender (oraclePivot pivotSrc keys "o"))
                      (sprintf "case %d, pivot index [%s] on %s" c (kindNames lk) (kindNames [ List.head rk ])) ]

// ---- Phase 423 — temporal columns as integer vectors, and the date functions over them ----

[<Tests>]
let temporalVectorTests =
    testList
        "Frame.Temporal"
        [ testCase "a date column and a timestamp column are VIEWS over Core's storage, in and out"
          <| fun _ ->
              let days = Vector.ofArray [| 20089; 20454; 19723 |]
              let seconds = Vector.ofArray [| 1735689600.0; 1704067200.0; 1767225600.0 |]
              let fraction = Vector.ofArray [| 1; 250; 999 |]

              let t: Table =
                  { Schema =
                      [ Field.create "d" DateType
                        Field.create "ts" (TimestampType TimeUnit.Milliseconds) ]
                    Columns =
                      [ Column.ofDates "d" days AllValid
                        Column.ofTimestamps "ts" TimeUnit.Milliseconds seconds (Some fraction) AllValid ] }

              let f = Frame.ofTable t

              match f.Vecs with
              | [| Dates(a, _); Stamps(unit, s, fr, _) |] ->
                  Expect.isTrue (obj.ReferenceEquals(a, (Vector.Unsafe.borrow days).Array)) "the days are borrowed"
                  Expect.equal unit TimeUnit.Milliseconds "the unit is carried"

                  Expect.isTrue
                      (obj.ReferenceEquals(s, (Vector.Unsafe.borrow seconds).Array))
                      "the seconds are borrowed"

                  Expect.isTrue
                      (obj.ReferenceEquals(fr, (Vector.Unsafe.borrow fraction).Array))
                      "the fraction is borrowed"
              | other -> failtestf "a Dates and a Stamps vector expected, got %A" other

              // The cells read off the vectors are the canonical texts Core renders.
              Expect.equal
                  [ for p in 0..2 -> Vec.cellAt f.Vecs[0] p ]
                  (Column.toCells t.Columns[0])
                  "the date cells are the column's"

              Expect.equal
                  [ for p in 0..2 -> Vec.cellAt f.Vecs[1] p ]
                  (Column.toCells t.Columns[1])
                  "the timestamp cells are the column's"

              // Out: the storage is handed back, not copied.
              let out = Frame.toTable f

              match out.Columns with
              | [ d; ts ] ->
                  match d.Data, ts.Data with
                  | ColumnData.Dates(dv, _), ColumnData.Timestamps(u, sv, Some fv, _) ->
                      Expect.isTrue
                          (obj.ReferenceEquals((Vector.Unsafe.borrow dv).Array, (Vector.Unsafe.borrow days).Array))
                          "days out"

                      Expect.equal u TimeUnit.Milliseconds "unit out"

                      Expect.isTrue
                          (obj.ReferenceEquals((Vector.Unsafe.borrow sv).Array, (Vector.Unsafe.borrow seconds).Array))
                          "seconds out"

                      Expect.isTrue
                          (obj.ReferenceEquals((Vector.Unsafe.borrow fv).Array, (Vector.Unsafe.borrow fraction).Array))
                          "fraction out"
                  | other -> failtestf "typed temporal data expected, got %A" other
              | other -> failtestf "two columns expected, got %A" other

              Expect.equal out t "the round trip is the table"

          testCase "a seconds timestamp column carries no fraction array, in or out"
          <| fun _ ->
              let seconds = Vector.ofArray [| 0.0; 86400.0 |]

              let t: Table =
                  { Schema = [ Field.create "ts" (TimestampType TimeUnit.Seconds) ]
                    Columns = [ Column.ofTimestamps "ts" TimeUnit.Seconds seconds None AllValid ] }

              let f = Frame.ofTable t

              match f.Vecs with
              | [| Stamps(TimeUnit.Seconds, _, fr, _) |] -> Expect.isTrue (isNull fr) "no fraction array"
              | other -> failtestf "a Stamps vector expected, got %A" other

              match (Frame.toTable f).Columns with
              | [ { Data = ColumnData.Timestamps(_, _, None, _) } ] -> ()
              | other -> failtestf "no fraction out, got %A" other

          testCase "sort, group and distinct over a date column answer what the text form answered"
          <| fun _ ->
              let t: Table =
                  { Schema = [ Field.create "d" DateType; Field.create "v" IntType ]
                    Columns =
                      [ column
                            "d"
                            DateType
                            [ Date "2026-03-01"
                              Null
                              Date "2025-12-31"
                              Date "2026-03-01"
                              Date "0001-01-01" ]
                        column "v" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5 ] ] }

              Expect.equal
                  (cellsOf "v" (okTable (DataFrame.evalPipeline [ Transform.sortBy [ "d", Asc ] ] t)))
                  [ Int 5; Int 3; Int 1; Int 4; Int 2 ]
                  "ascending, stable, nulls last"

              Expect.equal
                  (cellsOf "v" (okTable (DataFrame.evalPipeline [ Transform.sortBy [ "d", Desc ] ] t)))
                  [ Int 1; Int 4; Int 3; Int 5; Int 2 ]
                  "descending, nulls last"

              Expect.equal
                  (cellsOf
                      "n"
                      (okTable (
                          DataFrame.evalPipeline
                              [ GroupBy(
                                    [ "d" ],
                                    [ { Name = "n"
                                        Fn = Count
                                        Of = "v"
                                        Weight = None } ]
                                ) ]
                              t
                      )))
                  [ Int 2; Int 1; Int 1; Int 1 ]
                  "grouped by the day, the null its own group"

              Expect.equal
                  (Table.rowCount (okTable (DataFrame.evalPipeline [ Project [ "d", "d" ]; Distinct ] t)))
                  4
                  "distinct days"

          testCase "DatePart and DateDiffDays read the integer form, and agree with the row evaluator"
          <| fun _ ->
              let t: Table =
                  { Schema = [ Field.create "a" DateType; Field.create "b" DateType ]
                    Columns =
                      [ column "a" DateType [ Date "2024-02-29"; Date "1999-12-31"; Null; Date "2026-10-10" ]
                        column "b" DateType [ Date "2024-03-01"; Date "2000-01-01"; Date "2026-01-01"; Null ] ] }

              let pipeline =
                  [ Derive("y", ApplyFn(DatePart, [ litStr "year"; col "a" ]))
                    Derive("m", ApplyFn(DatePart, [ litStr "month"; col "a" ]))
                    Derive("dd", ApplyFn(DatePart, [ litStr "day"; col "a" ]))
                    Derive("diff", ApplyFn(DateDiffDays, [ col "a"; col "b" ])) ]

              let out = okTable (DataFrame.evalPipeline pipeline t)
              Expect.equal (cellsOf "y" out) [ Int 2024; Int 1999; Null; Int 2026 ] "year"
              Expect.equal (cellsOf "m" out) [ Int 2; Int 12; Null; Int 10 ] "month"
              Expect.equal (cellsOf "dd" out) [ Int 29; Int 31; Null; Int 10 ] "day"
              Expect.equal (cellsOf "diff" out) [ Int 1; Int 1; Null; Null ] "the difference in days"

              // The compiled tree took the day path: the date column reads as its day count.
              let frame = Frame.ofTable t

              match (DataFrame.compileExpr frame (DataFrame.resolveExpr Map.empty t.Schema (col "a"))).Node with
              | DataFrame.NDays _ -> ()
              | other -> failtestf "a day node expected over the date column, got %A" other

              // The errors are the row evaluator's, word for word.
              for e in
                  [ ApplyFn(DatePart, [ litStr "week"; col "a" ])
                    ApplyFn(DatePart, [ litInt 1; col "a" ]) ] do
                  let compiled =
                      DataFrame.runCompiled (DataFrame.compileExpr frame (DataFrame.resolveExpr Map.empty t.Schema e)) 0

                  let reference =
                      DataFrame.evalExprInRow Map.empty t.Schema [ Date "2024-02-29"; Date "2024-03-01" ] e

                  Expect.equal compiled reference (sprintf "%A" e)

          testCase "a cast of text to a date or a timestamp refuses a text that is not canonical, by name"
          <| fun _ ->
              let t: Table =
                  { Schema = [ Field.create "s" StringType ]
                    Columns = [ column "s" StringType [ Str "2026-02-30" ] ] }

              Expect.equal
                  (DataFrame.evalPipeline [ Derive("d", cast DateType (col "s")) ] t)
                  (Error(TypeError "cannot cast '2026-02-30' to date: not a canonical YYYY-MM-DD"))
                  "a day that does not exist"

              Expect.equal
                  (DataFrame.evalPipeline [ Derive("d", cast (TimestampType TimeUnit.Seconds) (col "s")) ] t)
                  (Error(TypeError "cannot cast '2026-02-30' to timestamp: not a canonical instant of its unit"))
                  "a date text is not an instant"

              let ok: Table =
                  { Schema = [ Field.create "s" StringType ]
                    Columns = [ column "s" StringType [ Str "2026-02-28" ] ] }

              match DataFrame.evalPipeline [ Derive("d", cast DateType (col "s")) ] ok with
              | Ok out ->
                  Expect.equal (cellsOf "d" out) [ Date "2026-02-28" ] "a canonical text casts"

                  match (Frame.ofTable out).Vecs with
                  | [| _; Dates _ |] -> ()
                  | other -> failtestf "the cast column is held as days, got %A" other
              | Error e -> failtestf "refused: %A" e ]

// ---- Phase 866: the calendar meanings (`docs/decisions/D0866.1.md`) ----

/// The four instant resolutions, each with one text of its own grain.
let private resolutions: (TimeUnit * string) list =
    [ TimeUnit.Seconds, "2024-02-29T23:59:59Z"
      TimeUnit.Milliseconds, "2024-02-29T23:59:59.999Z"
      TimeUnit.Microseconds, "2024-02-29T23:59:59.999999Z"
      TimeUnit.Nanoseconds, "2024-02-29T23:59:59.999999999Z" ]

/// The first day of `unit` containing `y-m-d`, by the platform calendar: a second implementation the
/// evaluator's integer arithmetic is held to (years `1`..`9999`, the range the platform's dates hold).
let private truncOracle (unit: string) (y: int) (m: int) (d: int) : string =
    let day = System.DateTime(y, m, d)

    let first =
        match unit with
        | "year" -> System.DateTime(y, 1, 1)
        | "quarter" -> System.DateTime(y, (m - 1) / 3 * 3 + 1, 1)
        | "month" -> System.DateTime(y, m, 1)
        | "week" -> day.AddDays(-(float ((int day.DayOfWeek + 6) % 7)))
        | _ -> day

    first.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)

let private units = [ "year"; "quarter"; "month"; "week"; "day" ]

/// Every row of `t` through the compiled expression and through the row evaluator: the same cell,
/// or the same error.
let private compiledAgrees (t: Table) (e: ColExpr) =
    let f = Frame.ofTable t
    let compiled = DataFrame.compileExpr f (DataFrame.resolveExpr Map.empty t.Schema e)

    for row in 0 .. Table.rowCount t - 1 do
        Expect.equal
            (DataFrame.runCompiled compiled row)
            (DataFrame.evalExprInRow Map.empty t.Schema (t.Columns |> List.map (fun c -> (Column.toCells c)[row])) e)
            (sprintf "%A at row %d" e row)

[<Tests>]
let calendarTests =
    testList
        "DataFrame.Calendar"
        [ testCase "a cast of an instant to a date is its UTC calendar day, at every resolution"
          <| fun _ ->
              for unit, text in resolutions do
                  let ty = TimestampType unit

                  let t: Table =
                      { Schema = [ Field.create "ts" ty ]
                        Columns =
                          [ column
                                "ts"
                                ty
                                [ Timestamp text
                                  Timestamp "1969-12-31T23:59:59Z"
                                  Timestamp "1970-01-01T00:00:00Z"
                                  Timestamp "0000-01-01T00:00:00Z"
                                  Timestamp "9999-12-31T23:59:59Z"
                                  Null ] ] }

                  let out =
                      okTable (DataFrame.evalPipeline [ Derive("d", cast DateType (col "ts")) ] t)

                  Expect.equal
                      (cellsOf "d" out)
                      [ Date "2024-02-29"
                        Date "1969-12-31"
                        Date "1970-01-01"
                        Date "0000-01-01"
                        Date "9999-12-31"
                        Null ]
                      (sprintf "the day of each instant, %A" unit)

                  match (Frame.ofTable out).Vecs with
                  | [| _; Dates _ |] -> ()
                  | other -> failtestf "the cast column is held as days, got %A" other

                  compiledAgrees t (cast DateType (col "ts"))

          testCase "a cast rounds toward negative infinity: the last instant before the epoch is the day before it"
          <| fun _ ->
              for text, day in
                  [ "1969-12-31T23:59:59Z", "1969-12-31"
                    "1969-12-31T23:59:59.999999999Z", "1969-12-31"
                    "1969-12-31T00:00:00Z", "1969-12-31"
                    "1970-01-01T00:00:00.000000001Z", "1970-01-01"
                    "1900-03-01T12:00:00Z", "1900-03-01" ] do
                  Expect.equal
                      (DataFrame.evalExprInRow Map.empty [] [] (cast DateType (litTimestamp text)))
                      (Ok(Date day))
                      text

              Expect.equal
                  (DataFrame.evalExprInRow Map.empty [] [] (cast DateType (litTimestamp "1970-01-01T24:00:00Z")))
                  (Error(TypeError "cannot cast '1970-01-01T24:00:00Z' to date: not a canonical instant"))
                  "an instant that does not exist is refused by name"

          testCase "dateTrunc over dates: the five units, leap days, quarter, year and week boundaries"
          <| fun _ ->
              let rows =
                  [ // day, then year, quarter, month, week
                    "2024-02-29", [ "2024-01-01"; "2024-01-01"; "2024-02-01"; "2024-02-26" ]
                    "2024-12-31", [ "2024-01-01"; "2024-10-01"; "2024-12-01"; "2024-12-30" ]
                    "2025-01-01", [ "2025-01-01"; "2025-01-01"; "2025-01-01"; "2024-12-30" ]
                    "2026-12-13", [ "2026-01-01"; "2026-10-01"; "2026-12-01"; "2026-12-07" ]
                    "2026-12-14", [ "2026-01-01"; "2026-10-01"; "2026-12-01"; "2026-12-14" ]
                    "1970-01-01", [ "1970-01-01"; "1970-01-01"; "1970-01-01"; "1969-12-29" ]
                    "2000-03-31", [ "2000-01-01"; "2000-01-01"; "2000-03-01"; "2000-03-27" ]
                    "1900-03-01", [ "1900-01-01"; "1900-01-01"; "1900-03-01"; "1900-02-26" ]
                    "0000-01-03", [ "0000-01-01"; "0000-01-01"; "0000-01-01"; "0000-01-03" ]
                    "9999-12-31", [ "9999-01-01"; "9999-10-01"; "9999-12-01"; "9999-12-27" ] ]

              let t: Table =
                  { Schema = [ Field.create "d" DateType ]
                    Columns = [ column "d" DateType ((rows |> List.map (fst >> Date)) @ [ Null ]) ] }

              let pipeline =
                  units
                  |> List.map (fun u -> Derive(u, ApplyFn(DateTrunc, [ litStr u; col "d" ])))

              let out = okTable (DataFrame.evalPipeline pipeline t)

              for i, u in List.indexed [ "year"; "quarter"; "month"; "week" ] do
                  Expect.equal
                      (cellsOf u out)
                      ((rows |> List.map (fun (_, firsts) -> Date(List.item i firsts))) @ [ Null ])
                      u

              Expect.equal (cellsOf "day" out) ((rows |> List.map (fst >> Date)) @ [ Null ]) "day is the day itself"

              for u in units do
                  Expect.equal
                      (out.Schema |> List.tryFind (fun f -> f.Name = u) |> Option.map _.Type)
                      (Some DateType)
                      (u + " is a date column")

                  compiledAgrees t (ApplyFn(DateTrunc, [ litStr u; col "d" ]))

              // The compiled tree truncates over the day count: a day node in, a day node out.
              match
                  (DataFrame.compileExpr
                      (Frame.ofTable t)
                      (DataFrame.resolveExpr Map.empty t.Schema (ApplyFn(DateTrunc, [ litStr "week"; col "d" ]))))
                      .Node
              with
              | DataFrame.NDays _ -> ()
              | other -> failtestf "a day node expected, got %A" other

          testCase "dateTrunc over dates agrees with the platform calendar on every unit over a drawn sample"
          <| fun _ ->
              let rng = System.Random 866

              for _ in 1..2000 do
                  let day = System.DateTime(1, 1, 1).AddDays(float (rng.Next 3652059))

                  let text =
                      day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)

                  for u in units do
                      Expect.equal
                          (DataFrame.evalExprInRow Map.empty [] [] (ApplyFn(DateTrunc, [ litStr u; litDate text ])))
                          (Ok(Date(truncOracle u day.Year day.Month day.Day)))
                          (u + " of " + text)

          testCase "dateTrunc over instants reads the UTC calendar day, at every resolution"
          <| fun _ ->
              for unit, text in resolutions do
                  let ty = TimestampType unit

                  let t: Table =
                      { Schema = [ Field.create "ts" ty ]
                        Columns =
                          [ column
                                "ts"
                                ty
                                [ Timestamp text
                                  Timestamp "1969-12-31T23:59:59Z"
                                  Timestamp "2025-01-01T00:00:00Z"
                                  Null ] ] }

                  let out =
                      okTable (
                          DataFrame.evalPipeline
                              (units
                               |> List.map (fun u -> Derive(u, ApplyFn(DateTrunc, [ litStr u; col "ts" ]))))
                              t
                      )

                  Expect.equal
                      (cellsOf "week" out)
                      [ Date "2024-02-26"; Date "1969-12-29"; Date "2024-12-30"; Null ]
                      (sprintf "week, %A" unit)

                  Expect.equal
                      (cellsOf "quarter" out)
                      [ Date "2024-01-01"; Date "1969-10-01"; Date "2025-01-01"; Null ]
                      (sprintf "quarter, %A" unit)

                  Expect.equal
                      (cellsOf "day" out)
                      [ Date "2024-02-29"; Date "1969-12-31"; Date "2025-01-01"; Null ]
                      (sprintf "day, %A" unit)

                  for u in units do
                      compiledAgrees t (ApplyFn(DateTrunc, [ litStr u; col "ts" ]))
                      // An instant's day is the cast's day, so truncating either agrees.
                      compiledAgrees t (ApplyFn(DateTrunc, [ litStr u; cast DateType (col "ts") ]))

          testCase "dateTrunc: the week of 0000-01-01 and 0000-01-02 begins before the first day a date holds"
          <| fun _ ->
              for text in [ "0000-01-01"; "0000-01-02" ] do
                  Expect.equal
                      (DataFrame.evalExprInRow Map.empty [] [] (ApplyFn(DateTrunc, [ litStr "week"; litDate text ])))
                      (Error(
                          OverflowError(
                              "dateTrunc: the week of "
                              + text
                              + " begins before 0000-01-01, the first day a date holds"
                          )
                      ))
                      text

              Expect.equal
                  (DataFrame.evalExprInRow
                      Map.empty
                      []
                      []
                      (ApplyFn(DateTrunc, [ litStr "week"; litTimestamp "0000-01-02T23:59:59Z" ])))
                  (Error(
                      OverflowError(
                          "dateTrunc: the week of 0000-01-02 begins before 0000-01-01, the first day a date holds"
                      )
                  ))
                  "an instant on that day"

              let t: Table =
                  { Schema = [ Field.create "d" DateType ]
                    Columns = [ column "d" DateType [ Date "0000-01-03"; Date "0000-01-02"; Date "0000-01-01" ] ] }

              for u in units do
                  compiledAgrees t (ApplyFn(DateTrunc, [ litStr u; col "d" ]))

          testCase "dateTrunc: a null expression is null whatever the unit; any other refusal is a TypeError"
          <| fun _ ->
              let eval e =
                  DataFrame.evalExprInRow Map.empty [] [] e

              let expects = Error(TypeError "dateTrunc expects (string unit, date/timestamp)")

              for unit in [ litStr "year"; litStr "fortnight"; litNull; litInt 1 ] do
                  Expect.equal (eval (ApplyFn(DateTrunc, [ unit; litNull ]))) (Ok Null) (sprintf "%A" unit)

              Expect.equal
                  (eval (ApplyFn(DateTrunc, [ litStr "Week"; litDate "2026-12-13" ])))
                  (Error(TypeError "dateTrunc: unknown unit 'Week'"))
                  "a unit is compared byte for byte"

              Expect.equal
                  (eval (ApplyFn(DateTrunc, [ litStr "hour"; litTimestamp "2026-12-13T10:00:00Z" ])))
                  (Error(TypeError "dateTrunc: unknown unit 'hour'"))
                  "no unit finer than a day"

              Expect.equal (eval (ApplyFn(DateTrunc, [ litNull; litDate "2026-12-13" ]))) expects "a null unit"
              Expect.equal (eval (ApplyFn(DateTrunc, [ litInt 1; litDate "2026-12-13" ]))) expects "an int unit"

              Expect.equal
                  (eval (ApplyFn(DateTrunc, [ litStr "year"; litStr "2026-12-13" ])))
                  expects
                  "a text is no date"

              Expect.equal (eval (ApplyFn(DateTrunc, [ litStr "year"; litInt 20000 ]))) expects "an int is no date"

              Expect.equal
                  (eval (ApplyFn(DateTrunc, [ litStr "year"; litDate "2026-02-30" ])))
                  (Error(TypeError "dateTrunc: '2026-02-30' is not a canonical date"))
                  "a date that does not exist"

              Expect.equal
                  (eval (ApplyFn(DateTrunc, [ litDate "2026-12-13" ])))
                  (Error(ArityError("DateTrunc", 2, 1)))
                  "two arguments"

              // Through the compiled tree, with the unit a constant, a column, or a column's nulls.
              let t: Table =
                  { Schema =
                      [ Field.create "u" StringType
                        Field.create "n" IntType
                        Field.create "d" DateType ]
                    Columns =
                      [ column "u" StringType [ Str "month"; Str "Week"; Null; Str "week"; Str "day" ]
                        column "n" IntType [ Int 1; Int 2; Int 3; Null; Int 5 ]
                        column
                            "d"
                            DateType
                            [ Date "2026-12-13"
                              Date "2026-12-13"
                              Date "2026-12-13"
                              Null
                              Date "0000-01-01" ] ] }

              for e in
                  [ ApplyFn(DateTrunc, [ col "u"; col "d" ])
                    ApplyFn(DateTrunc, [ col "n"; col "d" ])
                    ApplyFn(DateTrunc, [ litStr "fortnight"; col "d" ])
                    ApplyFn(DateTrunc, [ litNull; col "d" ])
                    ApplyFn(DateTrunc, [ litInt 1; col "d" ])
                    ApplyFn(DateTrunc, [ litStr "year"; col "u" ]) ] do
                  compiledAgrees t e

          testCase "dateTrunc rides the wire as `dateTrunc`, and the scalar roster names it"
          <| fun _ ->
              let pipeline = [ Derive("w", ApplyFn(DateTrunc, [ litStr "week"; col "d" ])) ]
              let wire = DataFrameCodec.encodePipeline pipeline
              Expect.stringContains wire "\"fn\":\"dateTrunc\"" "the token"
              Expect.equal (DataFrameCodec.decodePipeline wire) (Ok pipeline) "the round trip" ]

// ---- Phase 895: the 64-bit integer (`docs/decisions/D0895.1.md`) ----

/// A 64-bit integer column across the 32-bit boundary and past 2^53, beside one column of every other
/// numeric type, a group key and nulls.
let private wide: Table =
    tbl
        [ Field.create "k" Int64Type
          Field.create "i" IntType
          Field.create "f" FloatType
          Field.create "d" DecimalType
          Field.create "g" StringType ]
        [ column
              "k"
              Int64Type
              [ Int64 2147483648L
                Int64 -2147483649L
                Int64 9007199254740993L
                Int64 9007199254740992L
                Null
                Int64 1L ]
          column "i" IntType [ Int 1; Int 2; Int 3; Int 4; Int 5; Null ]
          column "f" FloatType [ Float 1.5; Float 2.5; Float 0.5; Float 1.0; Float 2.0; Float 3.0 ]
          column "d" DecimalType [ Decimal "0.5"; Decimal "1"; Decimal "-2.25"; Decimal "0"; Decimal "3"; Null ]
          column "g" StringType [ Str "a"; Str "a"; Str "b"; Str "b"; Str "a"; Str "b" ] ]

let private onWide pipeline = DataFrame.evalPipeline pipeline wide

/// One expression over no row: the reference arm.
let private ev (e: ColExpr) : Result<Cell, EvalError> =
    DataFrame.evalExprInRow Map.empty [] [] e

let private l (v: int64) = Lit(Int64 v)

let private refusedWith (needle: string) (r: Result<'a, EvalError>) (msg: string) =
    match r with
    | Error e -> Expect.stringContains (DataFrame.errorString e) needle msg
    | Ok v -> failtestf "%s: expected a refusal naming '%s', got %A" msg needle v

let private overflowNamed (needle: string) (r: Result<'a, EvalError>) (msg: string) =
    match r with
    | Error(OverflowError d) -> Expect.equal d needle msg
    | other -> failtestf "%s: expected OverflowError %s, got %A" msg needle other

let private present (cells: Cell list) =
    cells |> List.filter (fun c -> c <> Null)

[<Tests>]
let int64Tests =
    testList
        "Phase 895 - the 64-bit integer"
        [ test "comparison is exact across the 32-bit boundary and past 2^53, against an int and a decimal" {
              let kept pred =
                  onWide [ Filter pred ] |> okTable |> cellsOf "k"

              Expect.equal
                  (kept (Binary(Gt, Col "k", Lit(Int System.Int32.MaxValue))))
                  [ Int64 2147483648L; Int64 9007199254740993L; Int64 9007199254740992L ]
                  "past int32's top, against an int"

              Expect.equal
                  (kept (Binary(Ge, Col "k", l 9007199254740993L)))
                  [ Int64 9007199254740993L ]
                  "2^53 + 1 is kept and 2^53 is not: no double reads either"

              Expect.equal
                  (kept (Binary(Lt, Col "k", Lit(Decimal "-2147483648.5"))))
                  [ Int64 -2147483649L ]
                  "against a decimal, exactly"

              Expect.equal (ev (Binary(Eq, l 1L, Lit(Int 1)))) (Ok(Bool true)) "equal to an int of its value"
              Expect.equal (ev (Binary(Eq, l 1L, Lit Null))) (Ok Null) "a null operand is null"

              refusedWith
                  "between a 64-bit integer and a float"
                  (onWide [ Filter(Binary(Lt, Col "k", Col "f")) ])
                  "against a float, refused by name"
          }

          test "ordering, a sort key and a window ordered by one" {
              let sorted =
                  onWide [ Sort [ Slot.Lit "k", Asc ] ] |> okTable |> cellsOf "k" |> present

              Expect.equal
                  sorted
                  [ Int64 -2147483649L
                    Int64 1L
                    Int64 2147483648L
                    Int64 9007199254740992L
                    Int64 9007199254740993L ]
                  "a sort key orders exactly"

              let ranked =
                  onWide
                      [ Window
                            { PartitionBy = []
                              OrderBy = [ "k", Desc ]
                              Fn = RowNumber
                              Of = "k"
                              As = "rn" }
                        Filter(Not(IsNull(Col "k")))
                        Sort [ Slot.Lit "rn", Asc ] ]
                  |> okTable
                  |> cellsOf "k"

              Expect.equal
                  ranked
                  [ Int64 9007199254740993L
                    Int64 9007199254740992L
                    Int64 2147483648L
                    Int64 1L
                    Int64 -2147483649L ]
                  "a window ordered by one numbers its rows in exact order"
          }

          test
              "arithmetic with each numeric type: an int answers a 64-bit integer, a decimal a decimal, a float is refused" {
              let derived e =
                  onWide [ Derive("y", e) ] |> okTable |> cellsOf "y"

              Expect.equal
                  (derived (Binary(Add, Col "k", Col "i")))
                  [ Int64 2147483649L
                    Int64 -2147483647L
                    Int64 9007199254740996L
                    Int64 9007199254740996L
                    Null
                    Null ]
                  "with an int: exact, a 64-bit integer, nulls propagating"

              Expect.equal
                  (derived (Binary(Add, Col "k", Col "d")))
                  [ Decimal "2147483648.5"
                    Decimal "-2147483648"
                    Decimal "9007199254740990.75"
                    Decimal "9007199254740992"
                    Null
                    Null ]
                  "with a decimal: an exact decimal"

              Expect.equal (ev (Binary(Sub, Lit(Int 5), l 7L))) (Ok(Int64 -2L)) "an int minus a 64-bit integer"
              Expect.equal (ev (Binary(Mul, l 3037000499L, l 3037000499L))) (Ok(Int64 9223372030926249001L)) "mul"
              Expect.equal (ev (Binary(Mod, l -7L, Lit(Int 3)))) (Ok(Int64 -1L)) "mod keeps the dividend's sign"
              Expect.equal (ev (Binary(Mod, l 7L, l 0L))) (Ok Null) "mod by zero is null"
              Expect.equal (ev (Binary(Mod, l System.Int64.MinValue, l -1L))) (Ok(Int64 0L)) "MinValue mod -1 is 0"

              refusedWith "between a 64-bit integer and a float" (ev (Binary(Add, l 1L, Lit(Float 1.0)))) "a float"

              refusedWith
                  "division of a 64-bit integer"
                  (ev (Binary(Div, l 1L, Lit(Int 2))))
                  "division names its result"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (Binary(Add, Col "k", Col "i")))
                  (Some Int64Type)
                  "the static typer agrees: int64 + int is int64"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (Binary(Add, Col "k", Col "d")))
                  (Some DecimalType)
                  "int64 + decimal is decimal"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (Binary(Add, Col "k", Col "f")))
                  None
                  "int64 + float is undecided"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (Binary(Div, Col "k", Col "i")))
                  None
                  "int64 / int is undecided"
          }

          test "every overflow is refused with the exact result, never wrapped; an int's answers are unchanged" {
              let max = System.Int64.MaxValue
              let min = System.Int64.MinValue
              overflowNamed "add overflowed int64: 9223372036854775808" (ev (Binary(Add, l max, Lit(Int 1)))) "add"
              overflowNamed "sub overflowed int64: -9223372036854775809" (ev (Binary(Sub, l min, l 1L))) "sub"
              overflowNamed "mul overflowed int64: 18446744073709551614" (ev (Binary(Mul, l max, Lit(Int 2)))) "mul"
              overflowNamed "abs overflowed int64: 9223372036854775808" (ev (ApplyFn(Abs, [ l min ]))) "abs"

              overflowNamed
                  "pow overflowed int64: 4294967296^2"
                  (ev (ApplyFn(Pow, [ l 4294967296L; Lit(Int 2) ])))
                  "pow"

              overflowNamed
                  "add overflowed int32: 2147483648"
                  (ev (Binary(Add, Lit(Int System.Int32.MaxValue), Lit(Int 1))))
                  "an int's addition still refuses past 32 bits, and does not answer a 64-bit integer"

              Expect.equal (ev (Binary(Add, Lit(Int 1), Lit(Int 2)))) (Ok(Int 3)) "an int's answer keeps its type"
          }

          test "each cast, in both directions" {
              let cast ty c = ev (Cast(ty, Lit c))
              Expect.equal (cast Int64Type (Int 5)) (Ok(Int64 5L)) "int -> int64"
              Expect.equal (cast Int64Type (Bool true)) (Ok(Int64 1L)) "bool -> int64"
              Expect.equal (cast Int64Type (Float -2.75)) (Ok(Int64 -2L)) "float -> int64 truncates toward zero"

              Expect.equal
                  (cast Int64Type (Float 9007199254740994.0))
                  (Ok(Int64 9007199254740994L))
                  "a float past 2^53, exactly"

              Expect.equal
                  (cast Int64Type (Float -9.2233720368547758e18))
                  (Ok(Int64 System.Int64.MinValue))
                  "-2^63 is in range"

              overflowNamed
                  "float→int64 cast out of int64 range: 9.223372036854776E+18"
                  (cast Int64Type (Float 9.2233720368547758e18))
                  "2^63 is not"

              refusedWith "non-finite" (cast Int64Type (Float nan)) "NaN"
              Expect.equal (cast Int64Type (Decimal "-12.9")) (Ok(Int64 -12L)) "decimal -> int64 truncates"

              overflowNamed
                  "decimal→int64 cast out of int64 range: 9223372036854775808.5"
                  (cast Int64Type (Decimal "9223372036854775808.5"))
                  "decimal past the range"

              Expect.equal
                  (cast Int64Type (Str "9223372036854775807"))
                  (Ok(Int64 System.Int64.MaxValue))
                  "canonical text"

              refusedWith "not the canonical decimal text" (cast Int64Type (Str "+1")) "a non-canonical text"
              refusedWith "outside the 64-bit range" (cast Int64Type (Str "9223372036854775808")) "text past the range"
              refusedWith "cannot cast to int64" (cast Int64Type (Date "2026-01-01")) "a date"
              Expect.equal (cast IntType (Int64 -5L)) (Ok(Int -5)) "int64 -> int inside the band"

              overflowNamed
                  "int64→int cast out of int32 range: 2147483648"
                  (cast IntType (Int64 2147483648L))
                  "outside it"

              Expect.equal
                  (cast FloatType (Int64 9007199254740993L))
                  (Ok(Float 9007199254740992.0))
                  "int64 -> float: the nearest float, asked for"

              Expect.equal
                  (cast DecimalType (Int64 System.Int64.MinValue))
                  (Ok(Decimal "-9223372036854775808"))
                  "int64 -> decimal"

              Expect.equal (cast StringType (Int64 9007199254740993L)) (Ok(Str "9007199254740993")) "int64 -> string"
              Expect.equal (cast BoolType (Int64 0L)) (Ok(Bool false)) "int64 -> bool"
              Expect.equal (cast Int64Type Null) (Ok Null) "a null casts to null"
          }

          test "the scalar functions" {
              let fn f args = ev (ApplyFn(f, args))
              Expect.equal (fn Abs [ l -5L ]) (Ok(Int64 5L)) "abs"
              Expect.equal (fn Round [ l 7L ]) (Ok(Int64 7L)) "round is the integer itself"
              Expect.equal (fn Floor [ l 7L ]) (Ok(Int64 7L)) "floor"
              Expect.equal (fn Ceil [ l -7L ]) (Ok(Int64 -7L)) "ceil"
              Expect.equal (fn Pow [ l 3L; Lit(Int 3) ]) (Ok(Int64 27L)) "pow under a non-negative int exponent"
              refusedWith "pow of a 64-bit integer" (fn Pow [ l 3L; Lit(Int -1) ]) "a negative exponent"
              refusedWith "Sqrt(Cast(float, x))" (fn Sqrt [ l 4L ]) "sqrt names the cast"
              refusedWith "Exp(Cast(float, x))" (fn Exp [ l 4L ]) "exp names the cast"
              refusedWith "Ln(Cast(float, x))" (fn Ln [ l 4L ]) "ln names the cast"
              Expect.equal (fn Least [ l 5L; Lit(Int 3) ]) (Ok(Int 3)) "least across an int"
              refusedWith "incompatible" (fn Greatest [ l 5L; Lit(Float 1.0) ]) "greatest across a float"

              Expect.equal
                  (fn Concat [ Lit(Str "#"); l 9007199254740993L ])
                  (Ok(Str "#9007199254740993"))
                  "concat writes the digits"

              Expect.equal (fn Abs [ Lit Null ]) (Ok Null) "a null operand"

              Expect.equal
                  (ev (
                      Quotient(
                          l 7L,
                          Lit(Int 2),
                          { Scale = Slot.Lit 1
                            Mode = RoundingMode.HalfUp }
                      )
                  ))
                  (Ok(Decimal "3.5"))
                  "quotient is an exact decimal"

              Expect.equal
                  (ev (InList(l 9007199254740993L, [ l 9007199254740992L; l 9007199254740993L ])))
                  (Ok(Bool true))
                  "membership is exact"

              refusedWith
                  "cast it to a float first"
                  (ev (Interpolate(l 1L, [ 0.0, 0.0; 2.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)))
                  "a curve"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (ApplyFn(Round, [ Col "k" ])))
                  (Some Int64Type)
                  "round's static type"

              Expect.equal
                  (DataFrame.typeOf wide.Schema (ApplyFn(Abs, [ Col "k" ])))
                  (Some Int64Type)
                  "abs's static type"
          }

          test "each aggregate, a grouping key, and Count still an int" {
              let t =
                  onWide
                      [ GroupBy(
                            [ "g" ],
                            [ for name, fn in
                                  [ "sum", Sum
                                    "min", Min
                                    "max", Max
                                    "count", Count
                                    "distinct", CountDistinct
                                    "first", First
                                    "last", Last ] ->
                                  { Name = name
                                    Fn = fn
                                    Of = "k"
                                    Weight = None } ]
                        ) ]
                  |> okTable

              Expect.equal (cellsOf "sum" t) [ Int64 -1L; Int64 18014398509481986L ] "sum is exact past 2^53"
              Expect.equal (cellsOf "min" t) [ Int64 -2147483649L; Int64 1L ] "min"
              Expect.equal (cellsOf "max" t) [ Int64 2147483648L; Int64 9007199254740993L ] "max"
              Expect.equal (cellsOf "count" t) [ Int 2; Int 3 ] "count is an int"
              Expect.equal (cellsOf "distinct" t) [ Int 2; Int 3 ] "count distinct"
              Expect.equal (cellsOf "first" t) [ Int64 2147483648L; Int64 9007199254740993L ] "first"
              Expect.equal (cellsOf "last" t) [ Null; Int64 1L ] "last"

              let mean =
                  onWide
                      [ GroupBy(
                            [],
                            [ { Name = "m"
                                Fn = Mean
                                Of = "k"
                                Weight = None } ]
                        ) ]
                  |> okTable
                  |> cellsOf "m"

              match mean with
              | [ Float _ ] -> ()
              | other -> failtestf "a mean is a float: %A" other

              let keys =
                  onWide
                      [ GroupBy(
                            [ "k" ],
                            [ { Name = "n"
                                Fn = Count
                                Of = "k"
                                Weight = None } ]
                        ) ]
                  |> okTable
                  |> cellsOf "k"

              Expect.equal (List.length keys) 6 "2^53 and 2^53 + 1 are two groups, and the null its own"

              let edge =
                  tbl [ Field.create "x" Int64Type ] [ column "x" Int64Type [ Int64 System.Int64.MaxValue; Int64 1L ] ]

              match
                  DataFrame.evalPipeline
                      [ GroupBy(
                            [],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "x"
                                Weight = None } ]
                        ) ]
                      edge
              with
              | Error(OverflowError d) ->
                  Expect.stringContains d "9223372036854775808" "the sum's overflow names the exact total"
              | other -> failtestf "a sum past 64 bits is refused: %A" other
          }

          test "a join key against an int, and against a 64-bit integer past 2^53" {
              let right =
                  tbl
                      [ Field.create "ik" IntType; Field.create "lk" Int64Type ]
                      [ column "ik" IntType [ Int 1 ]
                        column "lk" Int64Type [ Int64 9007199254740993L ] ]

              let joined on =
                  onWide [ Join(Embedded right, on, Inner) ] |> okTable |> cellsOf "k"

              Expect.equal (joined [ "k", "ik" ]) [] "a 64-bit integer key matches only a 64-bit integer"
              Expect.equal (joined [ "k", "lk" ]) [ Int64 9007199254740993L ] "and that one exactly"

              Expect.equal
                  (onWide
                      [ Derive("kk", Cast(Int64Type, Col "i"))
                        Join(Embedded right, [ "kk", "lk" ], Inner) ]
                   |> okTable
                   |> cellsOf "k")
                  []
                  "a cast int key is a 64-bit integer key"
          }

          test "windows over a 64-bit integer column: exact running totals, a float mean, the overflow refused" {
              let over fn =
                  onWide
                      [ Filter(Not(IsNull(Col "k")))
                        Window
                            { PartitionBy = []
                              OrderBy = [ "k", Asc ]
                              Fn = fn
                              Of = "k"
                              As = "w" }
                        Sort [ Slot.Lit "k", Asc ] ]
                  |> okTable
                  |> cellsOf "w"

              Expect.equal
                  (over CumulSum)
                  [ Int64 -2147483649L
                    Int64 -2147483648L
                    Int64 0L
                    Int64 9007199254740992L
                    Int64 18014398509481985L ]
                  "a running total is exact"

              Expect.equal
                  (over RollingSum)
                  [ Int64 -2147483649L
                    Int64 -2147483648L
                    Int64 0L
                    Int64 9007201402224641L
                    Int64 18014400656965633L ]
                  "a rolling total is exact"

              Expect.equal (over CumulMax |> List.last) (Int64 9007199254740993L) "a running maximum keeps the type"

              match over RollingMean with
              | Float _ :: _ -> ()
              | other -> failtestf "a rolling mean is a float: %A" other

              let edge =
                  tbl [ Field.create "x" Int64Type ] [ column "x" Int64Type [ Int64 System.Int64.MaxValue; Int64 1L ] ]

              overflowNamed
                  "cumulSum overflowed int64: 9223372036854775808"
                  (DataFrame.evalPipeline
                      [ Window
                            { PartitionBy = []
                              OrderBy = [ "x", Desc ]
                              Fn = CumulSum
                              Of = "x"
                              As = "w" } ]
                      edge)
                  "a running total past the range"
          }

          test "the wire form round-trips, and a JSON number is not a 64-bit integer" {
              let p = [ Filter(Binary(Ge, Cast(Int64Type, Col "key"), l System.Int64.MinValue)) ]

              let text = DataFrameCodec.encodePipeline p

              Expect.stringContains text "\"value\":\"-9223372036854775808\"" "the digits travel as a string"
              Expect.stringContains text "\"type\":\"int64\"" "the cast names the type by its tag"
              Expect.equal (DataFrameCodec.decodePipeline text) (Ok p) "and read back"

              Expect.isError
                  (DataFrameCodec.decodePipeline
                      """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":7}}}]""")
                  "a number token is refused"
          } ]

// ---- Phase 852 (docs/decisions/D0852.1.md): the downsampling steps, Lttb and EnvelopeBin ----

/// A series: a row id `i`, the ordering `x` (of `xType`), the value `y` (of `yType`) and the withheld
/// flag `h`.
let private series (xType: ColumnType) (xs: Cell list) (yType: ColumnType) (ys: Cell list) (held: Cell list) : Table =
    tbl
        [ Field.create "i" IntType
          Field.create "x" xType
          Field.create "y" yType
          Field.create "h" BoolType ]
        [ column "i" IntType [ for k in 0 .. xs.Length - 1 -> Int k ]
          column "x" xType xs
          column "y" yType ys
          column "h" BoolType held ]

/// A float series over the int ordering `0 .. n - 1`, `None` a null value, nothing withheld.
let private floats (ys: float option list) : Table =
    series
        IntType
        [ for k in 0 .. ys.Length - 1 -> Int k ]
        FloatType
        (ys |> List.map (Option.map Float >> Option.defaultValue Null))
        (List.replicate ys.Length (Bool false))

let private ys (vs: float list) : Table = floats (vs |> List.map Some)

/// The ids of the rows a step kept, in output order.
let private kept (r: Result<Table, EvalError>) : int list =
    cellsOf "i" (okTable r)
    |> List.map (function
        | Int k -> k
        | c -> failtestf "not an id: %A" c)

let private lttb (threshold: int) (t: Table) =
    kept (DataFrame.evalPipeline [ Lttb(LttbSpec.create "x" "y" threshold) ] t)

let private envelope (buckets: int) (t: Table) =
    kept (DataFrame.evalPipeline [ EnvelopeBin(EnvelopeBinSpec.create "x" "y" buckets) ] t)

let private heldBy (spec: LttbSpec) = { spec with Withheld = Some "h" }

let private downsampleRefused (needle: string) (r: Result<Table, EvalError>) =
    match r with
    | Error(DownsampleError d) -> Expect.stringContains d needle "the refusal names it"
    | other -> failtestf "expected a DownsampleError naming %s, got %A" needle other

/// A reference written from D852.1's text alone, over plain lists, apart from the evaluator: the
/// rows (an ordering, a value, withheld) and the ids each reduction keeps.
module private DownsampleReference =

    let private roles (rows: (float option * float option * bool) list) =
        rows
        |> List.map (fun (x, y, held) ->
            if held then 2
            elif x.IsNone || y.IsNone then 1
            else 0)

    /// The kept break rows and the segments, each `(first, length)`.
    let private walk (roles: int list) : Set<int> * (int * int) list =
        let roles = List.toArray roles

        let rec go i keep segs =
            if i >= roles.Length then
                keep, List.rev segs
            else
                match roles[i] with
                | 0 ->
                    let stop =
                        [ i .. roles.Length - 1 ]
                        |> List.tryFind (fun k -> roles[k] <> 0)
                        |> Option.defaultValue roles.Length

                    go stop keep ((i, stop - i) :: segs)
                | 1 ->
                    let stop =
                        [ i .. roles.Length - 1 ]
                        |> List.tryFind (fun k -> roles[k] <> 1)
                        |> Option.defaultValue roles.Length

                    go stop (Set.add i keep) segs
                | _ -> go (i + 1) (Set.add i keep) segs

        go 0 Set.empty []

    let lttb (threshold: int) (rows: (float option * float option * bool) list) : int list =
        let xs = rows |> List.map (fun (x, _, _) -> defaultArg x 0.0) |> List.toArray
        let ys = rows |> List.map (fun (_, y, _) -> defaultArg y 0.0) |> List.toArray
        let roles = roles rows
        let points = roles |> List.filter ((=) 0) |> List.length
        let breaks, segs = walk roles

        let chosen =
            segs
            |> List.collect (fun (s, len) ->
                let budget =
                    max 3 (int ((int64 threshold * int64 len + int64 points - 1L) / int64 points))

                if len <= budget then
                    [ s .. s + len - 1 ]
                else
                    let b = budget - 2

                    let start j =
                        s + 1 + int (int64 j * int64 (len - 2) / int64 b)

                    let last = s + len - 1

                    let picks =
                        (s, [ 0 .. b - 1 ])
                        ||> List.mapFold (fun a j ->
                            let cx, cy =
                                if j = b - 1 then
                                    xs[last], ys[last]
                                else
                                    let next = [ start (j + 1) .. start (j + 2) - 1 ]
                                    let n = float next.Length

                                    List.sum (next |> List.map (fun r -> xs[r])) / n,
                                    List.sum (next |> List.map (fun r -> ys[r])) / n

                            let area r =
                                abs ((xs[a] - cx) * (ys[r] - ys[a]) - (xs[a] - xs[r]) * (cy - ys[a]))

                            // The earliest of the largest areas: a later row wins only by more.
                            let pick =
                                [ start j .. start (j + 1) - 1 ]
                                |> List.fold (fun best r -> if area r > area best then r else best) (start j)

                            pick, pick)
                        |> fst

                    s :: picks @ [ last ])

        Set.union breaks (Set.ofList chosen) |> Set.toList

    let envelope (buckets: int) (rows: (float option * float option * bool) list) : int list =
        let xs = rows |> List.map (fun (x, _, _) -> defaultArg x 0.0) |> List.toArray
        let ys = rows |> List.map (fun (_, y, _) -> defaultArg y 0.0) |> List.toArray
        let roles = roles rows
        let breaks, segs = walk roles
        let points = roles |> List.indexed |> List.filter (snd >> (=) 0) |> List.map fst

        let chosen =
            match points with
            | [] -> []
            | _ ->
                let origin = xs[List.head points] * 0.5
                let range = xs[List.last points] * 0.5 - origin

                let span r =
                    if range > 0.0 then
                        max 0 (min (buckets - 1) (int (floor ((xs[r] * 0.5 - origin) / range * float buckets))))
                    else
                        0

                segs
                |> List.collect (fun (s, len) ->
                    [ s .. s + len - 1 ]
                    |> List.groupBy span
                    |> List.collect (fun (_, piece) ->
                        let least =
                            piece |> List.fold (fun m r -> if ys[r] < ys[m] then r else m) piece.Head

                        let greatest =
                            piece |> List.fold (fun m r -> if ys[r] > ys[m] then r else m) piece.Head

                        [ piece.Head; least; greatest; List.last piece ]))

        Set.union breaks (Set.ofList chosen) |> Set.toList

/// A drawn series: an ordering that never decreases (with repeats), values over a wide range with
/// spikes, and gaps and withheld rows at drawn places.
let private drawnSeries (rng: System.Random) (n: int) : (float option * float option * bool) list =
    let mutable x = float (rng.Next(-50, 50))

    [ for _ in 1..n do
          if rng.Next 4 > 0 then
              x <- x + float (rng.Next 3) * 0.5

          let x' = if rng.Next 25 = 0 then None else Some x

          let y =
              if rng.Next 20 = 0 then
                  None
              elif rng.Next 15 = 0 then
                  Some(float (rng.Next(-1000, 1000)) * 10.0)
              else
                  Some(float (rng.Next(-100, 100)) / 4.0)

          x', y, rng.Next 30 = 0 ]

let private tableOfDrawn (rows: (float option * float option * bool) list) : Table =
    series
        FloatType
        (rows
         |> List.map (fun (x, _, _) -> x |> Option.map Float |> Option.defaultValue Null))
        FloatType
        (rows
         |> List.map (fun (_, y, _) -> y |> Option.map Float |> Option.defaultValue Null))
        (rows |> List.map (fun (_, _, h) -> Bool h))

[<Tests>]
let downsampleTests =
    testList
        "Phase 852 - Lttb and EnvelopeBin"
        [ test "lttb keeps the first row, the last, and the largest triangle of each bucket of a monotone series" {
              // Twelve rows of x squared to five: three buckets over the ten inner rows, [1, 4), [4, 7)
              // and [7, 11). The first bucket, against (0, 0) and the next bucket's mean (5, 77/3), weighs
              // |-5y + (77/3)x|: 20.67, 31.33 and 32 for rows 1, 2 and 3, so row 3 is kept.
              Expect.equal (lttb 5 (ys [ for k in 0..11 -> float (k * k) ])) [ 0; 3; 6; 8; 11 ] "the kept rows"
          }

          test "a spike and a trough narrower than one bucket are kept by both steps" {
              let spiky =
                  ys
                      [ for k in 0..19 ->
                            if k = 7 then 100.0
                            elif k = 13 then -50.0
                            else 0.0 ]

              Expect.equal (lttb 6 spiky) [ 0; 4; 7; 13; 14; 19 ] "lttb keeps the spike (7) and the trough (13)"

              // Three equal spans of x = 0 .. 19: rows 0 to 6, 7 to 12, 13 to 19. Each keeps its first,
              // its least, its greatest and its last row; a flat span's three are its first.
              Expect.equal (envelope 3 spiky) [ 0; 6; 7; 8; 12; 13; 14; 19 ] "envelopeBin keeps both extremes"
          }

          test "an equal-area tie keeps the earliest row, and a larger area wins" {
              // One bucket, rows 1 and 2, against (0, 0) and the last row (3, 0): the area is 3|y|.
              Expect.equal (lttb 3 (ys [ 0.0; 1.0; -1.0; 0.0 ])) [ 0; 1; 3 ] "a tie keeps the earlier row"
              Expect.equal (lttb 3 (ys [ 0.0; -1.0; 2.0; 0.0 ])) [ 0; 2; 3 ] "the larger area"

              // The envelope's tie: two equal least and two equal greatest values keep the earliest of each.
              Expect.equal (envelope 1 (ys [ 5.0; 1.0; 9.0; 1.0; 9.0; 4.0 ])) [ 0; 1; 2; 5 ] "the earliest extremes"
          }

          test "a series within the threshold, and a small one, is returned whole" {
              for n in 0..5 do
                  Expect.equal (lttb 5 (ys [ for k in 1..n -> float k ])) [ 0 .. n - 1 ] (sprintf "%d rows" n)

              Expect.equal (envelope 4 (ys [ 3.0; 1.0 ])) [ 0; 1 ] "two rows, one span each"
              Expect.equal (envelope 4 (ys [])) [] "no rows"
          }

          test "repeated timestamps are ordered chronologically, and a fraction is read as one" {
              // Offsets 0, 0, 1, 1.5, 1.5, 3, 3, 4, 6 and 6.25 seconds: `…01.5Z` is below `…01Z` as text and
              // above it in time, so an ordinal reading would refuse the series as decreasing.
              let stamps =
                  [ "2026-03-01T00:00:00Z"
                    "2026-03-01T00:00:00Z"
                    "2026-03-01T00:00:01Z"
                    "2026-03-01T00:00:01.5Z"
                    "2026-03-01T00:00:01.5Z"
                    "2026-03-01T00:00:03Z"
                    "2026-03-01T00:00:03Z"
                    "2026-03-01T00:00:04Z"
                    "2026-03-01T00:00:06Z"
                    "2026-03-01T00:00:06.25Z" ]

              let t =
                  series
                      (TimestampType TimeUnit.Milliseconds)
                      (stamps |> List.map Timestamp)
                      FloatType
                      ([ 1.0; 5.0; 2.0; 8.0; -3.0; 4.0; 4.0; 0.0; 7.0; 2.0 ] |> List.map Float)
                      (List.replicate 10 (Bool false))

              Expect.equal (lttb 4 t) [ 0; 3; 7; 9 ] "lttb over the instants"
              // Two spans of 3.125 seconds: the rows at 3 s fall in the first.
              Expect.equal (envelope 2 t) [ 0; 3; 4; 6; 7; 8; 9 ] "envelopeBin over the instants"
          }

          test "a gap splits the series, its first row is kept, and nothing is reduced across it" {
              let gappy =
                  floats
                      [ Some 1.0
                        Some 3.0
                        Some 2.0
                        None
                        None
                        Some 5.0
                        Some 9.0
                        Some 4.0
                        Some 6.0
                        None
                        Some 2.0
                        Some 8.0
                        Some 1.0
                        Some 7.0 ]

              // Eleven points, threshold six: the segments of three, four and four take shares of two,
              // three and three, at least three each. The first segment is kept whole; each other keeps
              // its ends and one row between. The gap runs (3, 4) and (9) keep their first rows.
              Expect.equal (lttb 6 gappy) [ 0; 1; 2; 3; 5; 6; 8; 9; 10; 11; 13 ] "lttb"
              Expect.equal (envelope 2 gappy) [ 0; 1; 2; 3; 5; 6; 7; 8; 9; 10; 11; 12; 13 ] "envelopeBin"

              // A null ordering is a gap too, and its value is never read.
              let t =
                  series
                      IntType
                      [ Int 0; Int 1; Null; Int 3; Int 4 ]
                      FloatType
                      ([ 1.0; 2.0; 3.0; 4.0; 5.0 ] |> List.map Float)
                      (List.replicate 5 (Bool false))

              Expect.equal (lttb 3 t) [ 0; 1; 2; 3; 4 ] "a null ordering splits the series"
          }

          test "a withheld row is always kept and splits the series; a null flag is not withheld" {
              let t =
                  series
                      IntType
                      [ for k in 0..11 -> Int k ]
                      FloatType
                      ([ 2.0; 6.0; 1.0; 9.0; 3.0; 3.0; 8.0; 0.0; 5.0; 4.0; 7.0; 1.0 ] |> List.map Float)
                      [ for k in 0..11 ->
                            if k = 4 || k = 10 then Bool true
                            elif k = 7 then Null
                            else Bool false ]

              let spec = heldBy (LttbSpec.create "x" "y" 4)
              Expect.equal (kept (DataFrame.evalPipeline [ Lttb spec ] t)) [ 0; 2; 3; 4; 5; 6; 9; 10; 11 ] "lttb"

              let env =
                  { EnvelopeBinSpec.create "x" "y" 2 with
                      Withheld = Some "h" }

              Expect.equal
                  (kept (DataFrame.evalPipeline [ EnvelopeBin env ] t))
                  [ 0; 2; 3; 4; 5; 6; 7; 9; 10; 11 ]
                  "envelopeBin"

              // Without the flag column, the same rows are one series.
              Expect.equal (lttb 4 t) [ 0; 3; 7; 11 ] "unflagged"
          }

          test "every kept row is an input row, whole, in input order" {
              let t =
                  tbl
                      [ Field.create "x" DateType
                        Field.create "y" DecimalType
                        Field.create "note" StringType ]
                      [ column "x" DateType [ for d in 1..9 -> Date(sprintf "2026-01-%02d" d) ]
                        column
                            "y"
                            DecimalType
                            ([ "1.5"; "0.25"; "7"; "-2"; "3.125"; "3.125"; "0"; "12.5"; "1" ]
                             |> List.map Decimal)
                        column "note" StringType [ for d in 1..9 -> Str(sprintf "n%d" d) ] ]

              let out =
                  okTable (DataFrame.evalPipeline [ EnvelopeBin(EnvelopeBinSpec.create "x" "y" 2) ] t)

              Expect.equal out.Schema t.Schema "the schema is the input's"

              // Two spans of four days: days 1 to 4, and 5 to 9 (the fifth, on the boundary, opens the
              // second). The first keeps day 1, its least (day 4), its greatest (day 3) and day 4; the
              // second day 5, its least (day 7), its greatest (day 8) and day 9.
              Expect.equal (cellsOf "note" out) ([ 1; 3; 4; 5; 7; 8; 9 ] |> List.map (sprintf "n%d" >> Str)) "the rows"

              Expect.equal
                  (cellsOf "y" out)
                  ([ "1.5"; "7"; "-2"; "3.125"; "0"; "12.5"; "1" ] |> List.map Decimal)
                  "the cells, unchanged"
          }

          test "an int64 value and a single-valued ordering are read" {
              let t =
                  series
                      IntType
                      (List.replicate 6 (Int 4))
                      Int64Type
                      ([ 9007199254740993L; -3L; 5L; 9007199254740993L; -3L; 0L ] |> List.map Int64)
                      (List.replicate 6 (Bool false))

              Expect.equal (envelope 5 t) [ 0; 1; 5 ] "one span: the first, the earliest least and greatest, the last"
              Expect.equal (lttb 3 t) [ 0; 1; 5 ] "lttb over one ordering value"
          }

          test "the threshold and the bucket count are refused below their least, before any row is read" {
              let empty = ys []

              for n in [ 2; 1; 0; -1; System.Int32.MinValue ] do
                  downsampleRefused
                      (sprintf "lttb: the threshold is %d; it must be at least 3" n)
                      (DataFrame.evalPipeline [ Lttb(LttbSpec.create "x" "y" n) ] empty)

              for n in [ 0; -1; System.Int32.MinValue ] do
                  downsampleRefused
                      (sprintf "envelopeBin: the bucket count is %d; it must be at least 1" n)
                      (DataFrame.evalPipeline [ EnvelopeBin(EnvelopeBinSpec.create "x" "y" n) ] empty)
          }

          test "a column the input lacks, or of a type the step does not read, is refused by name" {
              let t = ys [ 1.0; 2.0; 3.0 ]

              match DataFrame.evalPipeline [ Lttb(LttbSpec.create "x" "nope" 3) ] t with
              | Error(UnknownColumn("nope", _)) -> ()
              | other -> failtestf "expected UnknownColumn nope, got %A" other

              match
                  DataFrame.evalPipeline
                      [ Lttb
                            { LttbSpec.create "x" "y" 3 with
                                Withheld = Some "w" } ]
                      t
              with
              | Error(UnknownColumn("w", _)) -> ()
              | other -> failtestf "expected UnknownColumn w, got %A" other

              let typed (spec: EnvelopeBinSpec) (needle: string) =
                  match DataFrame.evalPipeline [ EnvelopeBin spec ] t with
                  | Error(TypeError d) -> Expect.stringContains d needle "the type refusal names the column"
                  | other -> failtestf "expected a TypeError naming %s, got %A" needle other

              typed (EnvelopeBinSpec.create "h" "y" 2) "the ordering column 'h' is a bool column"
              typed (EnvelopeBinSpec.create "x" "h" 2) "the value column 'h' is a bool column"

              typed
                  { EnvelopeBinSpec.create "x" "y" 2 with
                      Withheld = Some "y" }
                  "the withheld column 'y' is a float column"
          }

          test "an ordering that decreases is refused, naming the row" {
              downsampleRefused
                  "lttb: row 2: the ordering column 'x' decreases"
                  (DataFrame.evalPipeline
                      [ Lttb(LttbSpec.create "x" "y" 3) ]
                      (series
                          IntType
                          [ Int 0; Int 5; Int 4 ]
                          FloatType
                          [ Float 0.0; Float 0.0; Float 0.0 ]
                          [ Null; Null; Null ]))

              // A null between does not reset the ordering: 5, null, 4 still decreases, at row 3.
              downsampleRefused
                  "envelopeBin: row 3: the ordering column 'x' decreases"
                  (DataFrame.evalPipeline
                      [ EnvelopeBin(EnvelopeBinSpec.create "x" "y" 1) ]
                      (series
                          IntType
                          [ Int 0; Int 5; Null; Int 4 ]
                          FloatType
                          [ Float 0.0; Float 0.0; Float 0.0; Float 0.0 ]
                          [ Null; Null; Null; Null ]))
          }

          test "the slots bind from params: a threshold or a bucket count is a param" {
              let p =
                  [ Lttb
                        { LttbSpec.create "x" "y" 3 with
                            Threshold = Slot.Param "n" }
                    EnvelopeBin
                        { EnvelopeBinSpec.create "x" "y" 1 with
                            Buckets = Slot.Param "b" } ]

              Expect.equal (Transform.paramsOf p) [ "n"; "b" ] "both slots are params"
              Expect.equal (Transform.slotParamsOf p) [ "n"; "b" ] "and slot params"

              let t = ys [ for k in 0..11 -> float (k * k) ]
              let env = Map.ofList [ "n", Int 5; "b", Int 3 ]

              Expect.equal
                  (DataFrame.evalPipelineInEnv env p t)
                  (DataFrame.evalPipeline (Transform.substitute env p) t)
                  "a bound param answers as its literal"

              match DataFrame.evalPipeline p t with
              | Error(UnboundParam("n", _)) -> ()
              | other -> failtestf "expected UnboundParam n, got %A" other

              match DataFrame.evalPipelineInEnv (Map.ofList [ "n", Str "5" ]) p t with
              | Error(TypeError d) -> Expect.stringContains d "lttb threshold" "a string is not a threshold"
              | other -> failtestf "expected a TypeError, got %A" other
          }

          test "each spec's own slot functions: slotParams names a param, substituteSlots binds an int" {
              let l =
                  { LttbSpec.create "x" "y" 3 with
                      Threshold = Slot.Param "n" }

              let e =
                  { EnvelopeBinSpec.create "x" "y" 1 with
                      Buckets = Slot.Param "b" }

              Expect.equal (LttbSpec.slotParams l) [ "n" ] "lttb's param"
              Expect.equal (EnvelopeBinSpec.slotParams e) [ "b" ] "envelopeBin's param"
              Expect.equal (LttbSpec.slotParams (LttbSpec.create "x" "y" 3)) [] "a literal is no param"
              let env = Map.ofList [ "n", Int 7; "b", Str "4" ]
              Expect.equal (LttbSpec.substituteSlots env l) (LttbSpec.create "x" "y" 7) "an int binds"
              Expect.equal (EnvelopeBinSpec.substituteSlots env e) e "a string leaves the slot for the step to refuse"
              Expect.equal (Transform.verbName (Transform.Lttb l)) "lttb" "lttb's verb is its wire tag"
              Expect.equal (Transform.verbName (Transform.EnvelopeBin e)) "envelopeBin" "and envelopeBin's"
          }

          test "the wire: both steps round-trip, the withheld column only where named" {
              let steps =
                  [ Lttb(LttbSpec.create "t" "v" 500)
                    Lttb
                        { LttbSpec.create "t" "v" 3 with
                            Withheld = Some "held"
                            Threshold = Slot.Param "n" }
                    EnvelopeBin(EnvelopeBinSpec.create "t" "v" 64)
                    EnvelopeBin
                        { EnvelopeBinSpec.create "t" "v" 1 with
                            Withheld = Some "held" } ]

              let text = DataFrameCodec.encodePipeline steps

              Expect.stringContains text """{"$type":"lttb","threshold":500,"x":"t","y":"v"}""" "lttb, canonical"

              Expect.stringContains
                  text
                  """{"$type":"envelopeBin","buckets":64,"x":"t","y":"v"}"""
                  "envelopeBin, canonical"

              Expect.stringContains
                  text
                  """"threshold":{"$param":"n"},"withheld":"held"""
                  "a param slot and a withheld column"

              Expect.equal (DataFrameCodec.decodePipeline text) (Ok steps) "read back"

              Expect.isError
                  (DataFrameCodec.decodePipeline """[{"$type":"lttb","x":"t","y":"v"}]""")
                  "the threshold is required"

              Expect.isError
                  (DataFrameCodec.decodePipeline """[{"$type":"envelopeBin","buckets":"4","x":"t","y":"v"}]""")
                  "a bucket count is an int"
          }

          test "the static walk keeps the schema and names the columns the steps read" {
              let t = ys [ 1.0 ]
              let spec = heldBy (LttbSpec.create "x" "y" 3)

              match SchemaWalk.ofPipeline t.Schema [ Lttb spec; EnvelopeBin(EnvelopeBinSpec.create "x" "y" 2) ] with
              | SchemaKnowledge.Closed cols ->
                  Expect.equal (cols |> List.map _.Name) [ "i"; "x"; "y"; "h" ] "the input's names"
              | other -> failtestf "expected a closed schema, got %A" other

              Expect.equal (SchemaWalk.readsOf (Lttb spec)) [ "x"; "y"; "h" ] "lttb reads"

              Expect.equal
                  (SchemaWalk.readsOf (EnvelopeBin(EnvelopeBinSpec.create "x" "y" 2)))
                  [ "x"; "y" ]
                  "envelopeBin reads"
          }

          test "the planner prunes around a downsampling and moves no filter across it; it is not total" {
              let t = ys [ for k in 0..20 -> float ((k * 7) % 11) ]
              let step = Lttb(LttbSpec.create "x" "y" 5)

              Expect.isFalse (Plan.isTotal t.Schema step) "an ordering can decrease"

              let written =
                  [ Derive("spare", Lit(Int 1))
                    step
                    Filter(Binary(Gt, Col "y", Lit(Float 3.0)))
                    Project [ "i", "i" ] ]

              Expect.equal
                  (DataFrame.evalPipeline written t
                   |> Result.map (fun t -> ColumnCodec.encode (Embedded t)))
                  (DataFrame.evalPipelineAsWritten written t
                   |> Result.map (fun t -> ColumnCodec.encode (Embedded t)))
                  "planned and as written agree"

              Expect.isFalse
                  (Plan.rewrite t.Schema written
                   |> List.pairwise
                   |> List.exists (fun (a, b) ->
                       match a, b with
                       | Filter _, Lttb _ -> true
                       | _ -> false))
                  "no filter is moved ahead of the step"
          }

          test "the incremental seam re-evaluates a downsampling whole, by name, byte-equal to a full evaluation" {
              for step, verb in
                  [ Lttb(LttbSpec.create "x" "y" 4), "lttb"
                    EnvelopeBin(EnvelopeBinSpec.create "x" "y" 2), "envelopeBin" ] do
                  match Incremental.classifyStep true step with
                  | FallBack(StepNotRowLocal v) -> Expect.equal v verb "the verb's name"
                  | other -> failtestf "expected the named fall-back, got %A" other

                  let full = ys [ for k in 0..15 -> float ((k * 5) % 9) ]
                  let idw = RowIdentity.byColumn "i"
                  let before = okTable (DataFrame.evalPipeline [ Transform.limit 10 0 ] full)

                  let ok r =
                      match r with
                      | Ok v -> v
                      | Error e -> failtestf "%A" e

                  let state = ok (Incremental.primeOn idw [ step ] before)
                  let delta = ok (Delta.diff idw before full)
                  let refreshed = ok (Incremental.refreshOn idw [ step ] state delta full)

                  Expect.equal
                      (ColumnCodec.encode (Embedded(Incremental.result refreshed)))
                      (ColumnCodec.encode (Embedded(okTable (DataFrame.evalPipeline [ step ] full))))
                      "byte-equal to a full evaluation"
          }

          test "over drawn series both steps agree with the reference row for row, and keep what they must" {
              let rng = System.Random 852

              for round in 1..300 do
                  let rows = drawnSeries rng (rng.Next 120)
                  let t = tableOfDrawn rows
                  let threshold = 3 + rng.Next 30
                  let buckets = 1 + rng.Next 12

                  let what =
                      sprintf "round %d, %d rows, threshold %d, buckets %d" round rows.Length threshold buckets

                  let viaLttb =
                      kept (DataFrame.evalPipeline [ Lttb(heldBy (LttbSpec.create "x" "y" threshold)) ] t)

                  let viaEnvelope =
                      kept (
                          DataFrame.evalPipeline
                              [ EnvelopeBin
                                    { EnvelopeBinSpec.create "x" "y" buckets with
                                        Withheld = Some "h" } ]
                              t
                      )

                  Expect.equal viaLttb (DownsampleReference.lttb threshold rows) ("lttb: " + what)
                  Expect.equal viaEnvelope (DownsampleReference.envelope buckets rows) ("envelopeBin: " + what)

                  // What must be kept: every withheld row, and each segment's ends.
                  let indexed = List.indexed rows

                  for k, (x, y, h) in indexed do
                      let point (j: int) =
                          match List.tryItem j rows with
                          | Some(Some _, Some _, false) -> true
                          | _ -> false

                      let isPoint = x.IsSome && y.IsSome && not h

                      if h || (isPoint && (not (point (k - 1)) || not (point (k + 1)))) then
                          Expect.contains viaLttb k (sprintf "lttb keeps row %d: %s" k what)
                          Expect.contains viaEnvelope k (sprintf "envelopeBin keeps row %d: %s" k what)

                  // The bound: the threshold, three more per segment, and the kept break rows.
                  let segments =
                      indexed
                      |> List.filter (fun (k, (x, y, h)) ->
                          x.IsSome
                          && y.IsSome
                          && not h
                          && (k = 0
                              || (match rows[k - 1] with
                                  | Some _, Some _, false -> false
                                  | _ -> true)))
                      |> List.length

                  let breaks =
                      viaLttb
                      |> List.filter (fun k ->
                          match rows[k] with
                          | Some _, Some _, false -> false
                          | _ -> true)

                  Expect.isLessThanOrEqual
                      (viaLttb.Length - breaks.Length)
                      (threshold + 3 * segments)
                      ("lttb's bound: " + what)
          }

          test "a downsampling answers the same rows call after call" {
              let t = tableOfDrawn (drawnSeries (System.Random 8520) 400)

              let p =
                  [ Lttb(heldBy (LttbSpec.create "x" "y" 40))
                    EnvelopeBin(EnvelopeBinSpec.create "x" "y" 7) ]

              let first = DataFrame.evalPipeline p t

              for _ in 1..5 do
                  Expect.equal (DataFrame.evalPipeline p t) first "one answer"
          } ]

// ---- text read as an int answers alike under every culture ----

/// Runs `body` with `culture` current, on a thread of its own so no other test sees the culture, and
/// restores it before the thread ends. A failure in `body` is raised on the calling thread.
let private underCulture (culture: System.Globalization.CultureInfo) (body: unit -> unit) : unit =
    let mutable failure: exn option = None

    let thread =
        System.Threading.Thread(fun () ->
            let before = System.Globalization.CultureInfo.CurrentCulture

            try
                try
                    System.Globalization.CultureInfo.CurrentCulture <- culture
                    body ()
                with e ->
                    failure <- Some e
            finally
                System.Globalization.CultureInfo.CurrentCulture <- before)

    thread.Start()
    thread.Join()

    match failure with
    | Some e -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
    | None -> ()

/// Each culture, a text it reads as an integer differently from the invariant culture, and what it
/// answers for that text: `None` where it refuses it.
let private signCultures: (string * (string * int option) list) list =
    [ "ar-SA", [ "-5", None; "+5", None ]
      "fa-IR", [ "-5", None; "+5", None ]
      "sv-SE", [ "\u22125", Some -5 ] ]

/// The culture `name`, once the runtime is seen to hold its signs. A runtime in invariant-globalization
/// mode does not, and a test there would pass whatever the evaluator did, so it fails here instead.
let private cultureWithItsSigns (name: string) (own: (string * int option) list) : System.Globalization.CultureInfo =
    let culture = System.Globalization.CultureInfo.GetCultureInfo name
    let integer = System.Globalization.NumberStyles.Integer

    Expect.notEqual culture.NumberFormat.NegativeSign "-" (name + " has a minus sign of its own on this runtime")

    for text, expected in own do
        let read =
            match System.Int32.TryParse(text, integer, culture) with
            | true, v -> Some v
            | _ -> None

        Expect.equal read expected (sprintf "%s reads '%s' by its own signs on this runtime" name text)

    culture

/// `expr` over a one-row string column `s` holding `text`, through a pipeline and through the row
/// evaluator, both held to `expected`.
let private overText (expr: ColExpr) (text: string) (expected: Result<Cell, EvalError>) (label: string) =
    let expected = TextNumberSample.describe expected
    let schema = [ Field.create "s" StringType ]

    Expect.equal
        (TextNumberSample.describe (TextNumberSample.inPipeline expr text))
        expected
        (label + ", in a pipeline")

    Expect.equal
        (TextNumberSample.describe (DataFrame.evalExprInRow Map.empty schema [ Str text ] expr))
        expected
        (label + ", over a row")

[<Tests>]
let cultureTests =
    testList
        "DataFrame.Culture"
        [ for name, own in signCultures do
              testCase (sprintf "a cast of text to int under %s answers as the invariant culture does" name)
              <| fun _ ->
                  underCulture (cultureWithItsSigns name own) (fun () ->
                      for text, expected in
                          [ "-5", Ok(Int -5)
                            "+5", Ok(Int 5)
                            "5", Ok(Int 5)
                            "\u22125", Error(TypeError "cannot cast '\u22125' to int") ] do
                          overText (cast IntType (col "s")) text expected (sprintf "'%s' under %s" text name))

              testCase (sprintf "datePart of text under %s answers as the invariant culture does" name)
              <| fun _ ->
                  let unparseable text =
                      Error(TypeError("datePart: unparseable component in '" + text + "'"))

                  underCulture (cultureWithItsSigns name own) (fun () ->
                      for part, text, expected in
                          [ "month", "2024-05-01", Ok(Int 5)
                            for part, text in
                                [ "month", "2024--5-01"
                                  "month", "2024-+5-01"
                                  "month", "2024-\u22125-01"
                                  "year", "-024-05-01"
                                  "day", "2024-05-\u22121" ] do
                                part, text, unparseable text ] do
                          overText
                              (ApplyFn(DatePart, [ litStr part; col "s" ]))
                              text
                              expected
                              (sprintf "the %s of '%s' under %s" part text name)) ]

[<Tests>]
let textNumberTests =
    testList
        "DataFrame.TextNumbers"
        [ testCase "each text answers its number, or is refused by name, in every read (Phase 30)"
          <| fun _ ->
              for read, text, expected in TextNumberSample.cases do
                  let answer =
                      match expected with
                      | Some cell -> Ok cell
                      | None -> Error(TextNumberSample.refusal read text)

                  overText (TextNumberSample.expr read) text answer (sprintf "%A of %A" read text) ]

// ---- the text rules, and the cast of an instant, hold on every path that evaluates one (Phases 32 and 34) ----

/// `expr` over the column `s` of type `ty`, whose one cell is `cell text`, through every path of this package that evaluates a call, each held to
/// `expected`: the pipeline, planned and as written; the row evaluator; the compiled expression; a morsel
/// handed to a runner, held to the sequential step; and the incremental prime, and refresh from the row `before`, which `expr` answers.
let private onEveryPath
    (ty: ColumnType)
    (cell: string -> Cell)
    (expr: ColExpr)
    (before: string)
    (text: string)
    (expected: Result<Cell, EvalError>)
    (label: string)
    =
    let over (s: string) =
        { Schema = [ Field.create "k" IntType; Field.create "s" ty ]
          Columns = [ KitColumn.create "k" IntType [ Int 1 ]; KitColumn.create "s" ty [ cell s ] ] }

    let pipeline = [ Derive("v", expr) ]
    let table = over text

    let valueOf (answer: Result<Table, EvalError>) =
        answer
        |> Result.map (fun t -> t |> Table.tryColumn "v" |> Option.get |> Column.toCells |> List.head)

    let holds (path: string) (answer: Result<Cell, EvalError>) =
        Expect.equal answer expected (label + ", " + path)

    holds "in a pipeline" (valueOf (DataFrame.evalPipeline pipeline table))
    holds "as written" (valueOf (DataFrame.evalPipelineAsWritten pipeline table))
    holds "over a row" (DataFrame.evalExprInRow Map.empty table.Schema [ Int 1; cell text ] expr)

    let resolved = DataFrame.resolveExpr Map.empty table.Schema expr
    holds "compiled" (DataFrame.runCompiled (DataFrame.compileExpr (Frame.ofTable table) resolved) 0)

    // A hand-off takes no text column and a typed root, so the cell stands as a literal in a presence test. Half
    // a surrogate pair is no wire, so a step that holds one is not handed off.
    let literal arg =
        match arg with
        | Col "s" -> Lit(cell text)
        | _ -> arg

    let overLiteral =
        match expr with
        | ApplyFn(fn, args) -> ApplyFn(fn, args |> List.map literal)
        | Cast(target, arg) -> Cast(target, literal arg)
        | other -> other

    let failures, handed =
        MorselHandOffLaw.casesOf label Map.empty table [ Filter(IsNull overLiteral) ]
        |> MorselHandOffLaw.disagreements MorselHandOffLaw.inOrder 1

    let isWhole =
        text.EnumerateRunes()
        |> Seq.forall (fun rune -> rune <> System.Text.Rune.ReplacementChar)

    Expect.isEmpty failures (label + ", handed off")
    Expect.equal handed (if isWhole then 1 else 0) (label + ", is handed off")

    let byKey = RowIdentity.byColumn "k"

    holds "primed" (valueOf (Incremental.primeOn byKey pipeline table |> Result.map Incremental.result))

    let source = over before

    let state =
        Incremental.primeOn byKey pipeline source |> Result.toOption |> Option.get

    let delta = Delta.diff byKey source table |> Result.toOption |> Option.get

    holds
        "refreshed"
        (valueOf (
            Incremental.refreshOn byKey pipeline state delta table
            |> Result.map Incremental.result
        ))

[<Tests>]
let textRuleTests =
    testList
        "DataFrame.TextRules"
        [ testCase "datePart answers a part of ASCII digits alone, on every path (Phase 32)"
          <| fun _ ->
              for read, text, expected in TextNumberSample.cases do
                  match read with
                  | TextNumberSample.Part _ ->
                      let answer =
                          match expected with
                          | Some cell -> Ok cell
                          | None -> Error(TextNumberSample.refusal read text)

                      onEveryPath
                          StringType
                          Str
                          (TextNumberSample.expr read)
                          "1999-12-31"
                          text
                          answer
                          (sprintf "%A of %A" read text)
                  | _ -> ()

          testCase "substr refuses a cut between the halves of a character, on every path (Phase 32)"
          <| fun _ ->
              for text, start, length, answer in TextRuleSample.cuts do
                  onEveryPath
                      StringType
                      Str
                      (TextRuleSample.expr start length)
                      "before"
                      text
                      (TextRuleSample.expected answer)
                      (sprintf "substr of %s from %d for %d" (TextRuleSample.units text) start length) ]

// ---- a cast refuses an instant its target unit cannot hold (Phase 34) ----

/// Texts of one instant, each with the coarsest unit that holds it.
let private instants: (string * TimeUnit) list =
    [ "", TimeUnit.Seconds
      ".5", TimeUnit.Milliseconds
      ".125", TimeUnit.Milliseconds
      ".001", TimeUnit.Milliseconds
      ".1234", TimeUnit.Microseconds
      ".000001", TimeUnit.Microseconds
      ".1234567", TimeUnit.Nanoseconds
      ".000000001", TimeUnit.Nanoseconds ]
    |> List.map (fun (fraction, coarsest) -> "2024-05-06T07:08:09" + fraction + "Z", coarsest)

let private timeUnits =
    [ TimeUnit.Seconds
      TimeUnit.Milliseconds
      TimeUnit.Microseconds
      TimeUnit.Nanoseconds ]

/// The refusal, written out: the target's tag, and the coarsest unit's that holds the value.
let private finerThan (target: TimeUnit) (text: string) (coarsest: TimeUnit) : EvalError =
    let tag =
        function
        | TimeUnit.Seconds -> "timestamp"
        | TimeUnit.Milliseconds -> "timestamp_ms"
        | TimeUnit.Microseconds -> "timestamp_us"
        | TimeUnit.Nanoseconds -> "timestamp_ns"

    TypeError(
        sprintf
            "cannot cast '%s' to %s: a %s value's fraction is finer than the target unit holds: %s or finer is needed"
            text
            (tag target)
            (tag target)
            (tag coarsest)
    )

/// One column `t` of milliseconds: a value a whole second holds, and one it does not.
let private halfSecond: Table =
    let ty = TimestampType TimeUnit.Milliseconds

    tbl
        [ Field.create "n" IntType; Field.create "t" ty ]
        [ column "n" IntType [ Int 0; Int 1 ]
          column "t" ty [ Timestamp "2024-05-06T07:08:09.5Z"; Timestamp "2024-05-06T07:08:09Z" ] ]

[<Tests>]
let instantCastTests =
    testList
        "DataFrame.InstantCasts"
        [ testCase "a cast answers an instant its target unit holds and refuses any other, on every path (Phase 34)"
          <| fun _ ->
              let mutable answered, refused = 0, 0

              for text, coarsest in instants do
                  for source in timeUnits |> List.filter (TimeUnit.widens coarsest) do
                      for target in timeUnits do
                          let expected =
                              if TimeUnit.widens coarsest target then
                                  answered <- answered + 1
                                  Ok(Timestamp text)
                              else
                                  refused <- refused + 1
                                  Error(finerThan target text coarsest)

                          onEveryPath
                              (TimestampType source)
                              Timestamp
                              (cast (TimestampType target) (col "s"))
                              "2024-05-06T07:08:00Z"
                              text
                              expected
                              (sprintf "%s from %A to %A" text source target)

              Expect.equal (answered, refused) (53, 23) "both sides of the rule are reached"

          testCase "the refusal is the cast's own, wherever its answer goes (Phase 34)"
          <| fun _ ->
              let toSecond = cast (TimestampType TimeUnit.Seconds) (col "t")

              let refusal =
                  Error(finerThan TimeUnit.Seconds "2024-05-06T07:08:09.5Z" TimeUnit.Milliseconds)

              for label, pipeline in
                  [ "a comparison", [ Derive("y", toSecond .< col "t") ]
                    "a filter", [ Filter(toSecond .= col "t") ]
                    "a coalesce", [ Derive("y", Coalesce [ Lit Null; toSecond ]) ]
                    "a group key", [ Derive("y", toSecond); GroupBy([ "y" ], []) ]
                    "a cast straight back", [ Derive("y", cast (TimestampType TimeUnit.Milliseconds) toSecond) ]
                    "a cast to a text", [ Derive("y", cast StringType toSecond) ]
                    "a cast to a date", [ Derive("y", cast DateType toSecond) ]
                    "a presence test", [ Derive("y", IsNull toSecond) ]
                    "a column that is dropped", [ Derive("y", toSecond); Project [ "n", "n" ] ] ] do
                  Expect.equal (DataFrame.evalPipeline pipeline halfSecond) refusal label
                  Expect.equal (DataFrame.evalPipelineAsWritten pipeline halfSecond) refusal (label + ", as written")

                  // The same pipeline over the row the second holds is answered.
                  let whole = Filter(col "n" .= litInt 1)
                  DataFrame.evalPipeline (whole :: pipeline) halfSecond |> okTable |> ignore

          testCase "a null, and a timestamp cell whose text is no canonical instant, are cast as they were (Phase 34)"
          <| fun _ ->
              for unit in timeUnits do
                  for cell in
                      [ Null
                        Timestamp "not an instant"
                        Timestamp "2024-05-06T07:08:09.50Z"
                        Timestamp "2024-05-06" ] do
                      Expect.equal
                          (DataFrame.evalExprInRow Map.empty [] [] (cast (TimestampType unit) (Lit cell)))
                          (Ok cell)
                          (sprintf "%A to %A" cell unit)

          testCase "no drawn cast of an instant answers a table that cannot be read back (Phase 34)"
          <| fun _ ->
              let rng = System.Random 34
              let pick (xs: 'a list) = xs[rng.Next xs.Length]
              let mutable answered, refused = 0, 0

              for k in 1..3000 do
                  let source = pick timeUnits
                  let ty = TimestampType source

                  let held =
                      instants
                      |> List.filter (snd >> fun u -> TimeUnit.widens u source)
                      |> List.map fst

                  let cells =
                      List.init (rng.Next 4) (fun _ -> if rng.Next 6 = 0 then Null else Timestamp(pick held))

                  let table =
                      tbl
                          [ Field.create "n" IntType; Field.create "t" ty ]
                          [ column "n" IntType (List.init cells.Length Int); column "t" ty cells ]

                  let rec drawn depth =
                      match rng.Next(if depth > 2 then 2 else 6) with
                      | 0 -> col "t"
                      | 1 -> Lit(Timestamp(fst (pick instants)))
                      | 2 -> Coalesce [ drawn (depth + 1); drawn (depth + 1) ]
                      | _ -> cast (TimestampType(pick timeUnits)) (drawn (depth + 1))

                  let after =
                      pick
                          [ []
                            [ Filter(col "n" .> litInt 0) ]
                            [ Project [ "n", "n" ] ]
                            [ Transform.sortBy [ "y", Asc ] ]
                            [ Distinct ] ]

                  let pipeline = Derive("y", cast (TimestampType(pick timeUnits)) (drawn 0)) :: after

                  let planned = DataFrame.evalPipeline pipeline table
                  Expect.equal planned (DataFrame.evalPipelineAsWritten pipeline table) (sprintf "draw %d, planned" k)

                  match planned with
                  | Ok t ->
                      answered <- answered + 1

                      Expect.isOk
                          (ColumnCodec.decode (ColumnCodec.encode (Embedded t)))
                          (sprintf "draw %d reads back" k)
                  | Error(TypeError _) -> refused <- refused + 1
                  | Error e -> failtestf "draw %d: %A" k e

              Expect.isGreaterThan answered 1000 "the draw answers"
              Expect.isGreaterThan refused 300 "and it refuses" ]
