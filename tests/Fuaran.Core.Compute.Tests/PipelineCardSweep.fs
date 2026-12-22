module Fuaran.Compute.Tests.PipelineCardSweep

// ---------------------------------------------------------------------------
// Phase 623 (D623.1): the cards' refusals, read from the evaluator's side.
//
// PipelineCardTests checks that each refusal a card names can occur. This file checks the other
// direction: it drives every member over a wide pool (a value of every column type, the extremes of
// each, every expression class that can refuse, unbound and wrongly bound slots, two units, sources
// that cannot be resolved; then seeded random fits under every admitted family and link at magnitudes
// from the least subnormal to the largest float, and seeded random tables of colliding names through
// every relational step) and fails on any refusal a card does not name, and on any exception at all.
// Each probe is charged to the cards whose member it exercises:
//
//   * a step's card names every refusal of what it carries: its expressions, its slots, its
//     aggregates and its window functions;
//   * a function's card names the refusals the function answers over literal and column arguments;
//   * a family's or a link's card names the refusals a fit answers under it over numeric data.
//
// And the sweep must REACH every refusal a card names, so a card cannot name one the evaluator never
// answers. A go-red case each way. Then the answer types: every scalar, window and aggregate function
// over a column of every type, against the line its card states (PipelineTyping). Then each limit a
// card states, pinned from both sides.
// ---------------------------------------------------------------------------

open System
open System.Collections.Generic
open Expecto
open Microsoft.FSharp.Reflection
open Fuaran.Core
open Fuaran.Compute

// ── probes ─────────────────────────────────────────────────────────────────────────────────────────

/// One evaluation the sweep runs, and the cards it is charged to. A tag admits an exception on the
/// allow-list.
type private Probe =
    { Cards: string list
      What: string
      Steps: Transform list
      Input: Table }

type private Outcome =
    | Answered
    | Refused of string
    | Threw of exn

let private caseName (e: EvalError) =
    (fst (FSharpValue.GetUnionFields(e, typeof<EvalError>))).Name

/// The parameters every probe evaluates under: one of each type, and none named `nope`.
let private env: Map<string, Cell> =
    Map.ofList
        [ "pStr", Str "q"
          "pInt", Int 1
          "pNeg", Int -1
          "pBig", Int Int32.MaxValue
          "pLong", Int64 2L
          "pFloat", Float 1.5
          "pBool", Bool true
          "pDate", Date "2020-01-01"
          "pDec", Decimal "1.5" ]

let private run (p: Probe) : Outcome =
    try
        match DataFrame.evalPipelineInEnv env p.Steps p.Input with
        | Ok _ -> Answered
        | Error e -> Refused(caseName e)
    with e ->
        Threw e

let private tableOf (cols: (string * ColumnType * Cell list) list) : Table =
    { Schema = cols |> List.map (fun (n, t, _) -> Field.create n t)
      Columns =
        cols
        |> List.map (fun (n, t, cs) ->
            match Column.ofCells n t cs with
            | Ok c -> c
            | Error e -> failwithf "the sweep's column %s cannot be built: %A" n e) }

let private unitOf (text: string) : UnitOfMeasure =
    match Unit.parse text with
    | Ok u -> u
    | Error e -> failwithf "not a unit: %s (%A)" text e

/// A table whose named columns carry units.
let private withUnits (units: (string * string) list) (t: Table) : Table =
    { t with
        Schema =
            t.Schema
            |> List.map (fun f ->
                match units |> List.tryFind (fst >> (=) f.Name) with
                | Some(_, u) -> f |> Field.withUnit (unitOf u)
                | None -> f) }

// ── the card each member is ────────────────────────────────────────────────────────────────────────

let private cardIds: string list =
    PipelineCards.cards |> List.map (fun c -> c.Identity.Id)

/// The card of a union case: the id in its group whose last segment, less its hyphens, is the case's
/// name in lower case (`StdDev` is `stddev`, `NTile` is `ntile`, `DateDiffDays` is `date-diff-days`).
let private idOf (group: string) (case: string) : string =
    let prefix = "compute." + group + "."

    match
        cardIds
        |> List.tryFind (fun id ->
            id.StartsWith prefix
            && id.Substring(prefix.Length).Replace("-", "") = case.ToLowerInvariant())
    with
    | Some id -> id
    | None -> failwithf "no card for %s.%s" group case

let private nameOf (x: obj) =
    (fst (FSharpValue.GetUnionFields(x, x.GetType()))).Name

let private step (s: string) = "compute.transform." + s
let private scalarId (f: ScalarFn) = idOf "scalar-fn" (nameOf f)
let private aggId (f: AggFn) = idOf "agg-fn" (nameOf f)
let private windowId (f: WindowFn) = idOf "window-fn" (nameOf f)
let private familyId (f: FitFamily) = idOf "fit-family" (nameOf f)
let private linkId (l: FitLink) = idOf "fit-link" (nameOf l)

let private nullary<'T> () : 'T list =
    FSharpType.GetUnionCases typeof<'T>
    |> Array.filter (fun c -> c.GetFields().Length = 0)
    |> Array.map (fun c -> FSharpValue.MakeUnion(c, [||]) :?> 'T)
    |> List.ofArray

// ── the pools ──────────────────────────────────────────────────────────────────────────────────────

let private int32s =
    [ Int 0; Int 1; Int -1; Int 2; Int 31; Int Int32.MaxValue; Int Int32.MinValue ]

let private int64s =
    [ Int64 0L
      Int64 3L
      Int64 -4L
      Int64 63L
      Int64 Int64.MaxValue
      Int64 Int64.MinValue ]

let private floats =
    [ 0.0
      -0.0
      0.5
      -0.5
      2.5
      0.49999999999999994
      4503599627370497.0
      1e308
      -1e308
      5e-324
      nan
      infinity
      -infinity ]
    |> List.map Float

let private decimals =
    [ "0"; "1.50"; "-2.5"; "79228162514264337593543950335"; "-0.0001" ]
    |> List.map Decimal

let private strings =
    [ ""
      "a"
      "year"
      "quarter"
      "month"
      "week"
      "day"
      "hour"
      "2020-02-29"
      "2020-02-30"
      "xx" ]
    |> List.map Str

let private dates =
    [ "2020-02-29"; "0000-01-01"; "0000-01-02"; "0000-01-03"; "9999-12-31" ]
    |> List.map Date

let private stamps =
    [ "2020-02-29T10:00:00Z"; "0000-01-01T00:00:00Z"; "9999-12-31T23:59:59Z" ]
    |> List.map Timestamp

/// Every cell the scalar sweep reads: null, and each type at its ordinary values and its extremes.
let private everyCell: Cell list =
    [ Null ]
    @ int32s
    @ int64s
    @ floats
    @ decimals
    @ strings
    @ [ Bool true; Bool false ]
    @ dates
    @ stamps

/// The cells the three-argument sweep reads: fewer, each type and its edges still there.
let private fewCells: Cell list =
    [ Null
      Int 0
      Int -1
      Int 2
      Int Int32.MaxValue
      Int Int32.MinValue
      Int64 Int64.MinValue
      Float nan
      Float 2.5
      Decimal "1.50"
      Str ""
      Str "ab"
      Str "week"
      Bool true
      Date "0000-01-01"
      Timestamp "2020-02-29T10:00:00Z" ]

let private oneRow = tableOf [ "u", IntType, [ Int 0 ] ]

// ── the scalar functions ───────────────────────────────────────────────────────────────────────────

let private scalarProbes () : Probe seq =
    let probe (f: ScalarFn) (args: Cell list) =
        { Cards = [ scalarId f; step "derive" ]
          What = sprintf "%A over %A" f args
          Steps = [ Derive("z", ApplyFn(f, args |> List.map Lit)) ]
          Input = oneRow }

    // Columns of each type, two of them in two units, read by column rather than as literals.
    let united =
        tableOf
            [ "len", FloatType, [ Float 1.5 ]
              "dur", FloatType, [ Float 2.0 ]
              "km", FloatType, [ Float 3.0 ]
              "n", IntType, [ Int Int32.MinValue ]
              "l", Int64Type, [ Int64 Int64.MaxValue ]
              "s", StringType, [ Str "week" ]
              "d", DateType, [ Date "0000-01-01" ]
              "t", TimestampType TimeUnit.Seconds, [ Timestamp "2020-02-29T10:00:00Z" ] ]
        |> withUnits [ "len", "m"; "dur", "s"; "km", "km" ]

    let columns = [ "len"; "dur"; "km"; "n"; "l"; "s"; "d"; "t" ] |> List.map Col

    // The counts of arguments a function admits: at a count it refuses by arity, one probe says so.
    let admits (f: ScalarFn) (n: int) =
        match run (probe f (List.replicate n (Int 1))) with
        | Refused "ArityError" -> false
        | _ -> true

    seq {
        for f in nullary<ScalarFn> () do
            yield probe f []
            yield probe f [ Int 1; Int 1; Int 1; Int 1 ]

            for a in everyCell do
                yield probe f [ a ]

            if admits f 2 then
                for a in everyCell do
                    for b in everyCell do
                        yield probe f [ a; b ]
            else
                yield probe f [ Int 1; Int 1 ]

            if admits f 3 then
                for a in fewCells do
                    for b in fewCells do
                        for c in fewCells do
                            yield probe f [ a; b; c ]
            else
                yield probe f [ Int 1; Int 1; Int 1 ]

            for n in 1..3 do
                for args in
                    List.replicate n columns
                    |> List.fold
                        (fun acc xs ->
                            [ for a in acc do
                                  for x in xs -> a @ [ x ] ])
                        [ [] ] do
                    yield
                        { Cards = [ scalarId f; step "derive" ]
                          What = sprintf "%A over columns %A" f args
                          Steps = [ Derive("z", ApplyFn(f, args)) ]
                          Input = united }
    }

// ── the expressions a step carries ─────────────────────────────────────────────────────────────────

/// The table expression-carrying steps read: numbers, a string, a decimal, two units, a group.
let private exprTable =
    tableOf
        [ "g", StringType, [ Str "a"; Str "a"; Str "a"; Str "a"; Str "b"; Str "b"; Str "b"; Str "b" ]
          "x", FloatType, [ for k in 1..8 -> Float(float k) ]
          "y", FloatType, [ 2.0; 3.0; 5.0; 4.0; 7.0; 8.0; 8.0; 11.0 ] |> List.map Float
          "o", IntType, [ for k in 1..8 -> Int k ]
          "s", StringType, List.replicate 8 (Str "s")
          "m", DecimalType, List.replicate 8 (Decimal "2.5")
          "len", FloatType, List.replicate 8 (Float 1.0)
          "dur", FloatType, List.replicate 8 (Float 1.0) ]
    |> withUnits [ "len", "m"; "dur", "s" ]

let private rounding (scale: Slot<int>) =
    { Scale = scale
      Mode = RoundingMode.HalfEven }

/// Every expression class that can refuse.
let private refusingExprs: (string * ColExpr) list =
    [ "an int32 total past the range", Binary(Add, Lit(Int Int32.MaxValue), Lit(Int 1))
      "an int64 product past the range", Binary(Mul, Lit(Int64 Int64.MaxValue), Lit(Int64 2L))
      "a string added to a number", Binary(Add, Col "s", Lit(Int 1))
      "a division by zero", Binary(Div, Col "o", Lit(Int 0))
      "a remainder by zero", Binary(Mod, Col "o", Lit(Int 0))
      "a decimal divided by zero", Binary(Div, Col "m", Lit(Decimal "0"))
      "a function with no argument", ApplyFn(Abs, [])
      "a function of a string", ApplyFn(Sqrt, [ Col "s" ])
      "the clock's day", Now NowGrain.Date
      "the clock's instant", Now NowGrain.Timestamp
      "an unbound parameter", Param "nope"
      "a parameter bound to a string, added", Binary(Add, Param "pStr", Lit(Int 1))
      "a call to no definition", Call("nope", [])
      "an argument outside a definition", Arg "q"
      "an unbound list", InParam(Col "x", "nope")
      "a list bound to a number", InParam(Col "x", "pInt")
      "one knot", Interpolate(Col "x", [ 1.0, 1.0 ], InterpKind.Linear, InterpOutside.Clamp)
      "knots out of order", Interpolate(Col "x", [ 2.0, 1.0; 1.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)
      "a knot that is not finite", Interpolate(Col "x", [ 1.0, nan; 2.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)
      "an unbound curve", InterpolateParam(Col "x", "nope", InterpKind.Linear, InterpOutside.Clamp)
      "a curve bound to a number", InterpolateParam(Col "x", "pInt", InterpKind.Linear, InterpOutside.Clamp)
      "a curve over a string", Interpolate(Col "s", [ 1.0, 1.0; 2.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)
      "a cast of an unreadable string", Cast(IntType, Lit(Str "xx"))
      "a cast past the int32 range", Cast(IntType, Lit(Float 1e300))
      "a cast of a decimal past the float range", Cast(FloatType, Lit(Decimal("1" + String('0', 400))))
      "an unbound rounding scale", Rounded(Col "x", rounding (Slot.Param "nope"))
      "a rounding scale bound to a string", Rounded(Col "x", rounding (Slot.Param "pStr"))
      "a huge rounding scale", Rounded(Col "x", rounding (Slot.Lit 1000000))
      "a negative rounding scale", Rounded(Col "m", rounding (Slot.Lit -5))
      "a quotient by zero", Quotient(Col "m", Lit(Decimal "0"), rounding (Slot.Lit 2))
      "a quotient of strings", Quotient(Col "s", Col "s", rounding (Slot.Lit 2))
      "two units added", Binary(Add, Col "len", Col "dur")
      "a conversion across dimensions", Convert(Col "len", unitOf "s")
      "a conversion of a column with no unit", Convert(Col "x", unitOf "m")
      "abs of the least int32", ApplyFn(Abs, [ Lit(Int Int32.MinValue) ])
      "abs of the least int64", ApplyFn(Abs, [ Lit(Int64 Int64.MinValue) ])
      "pow past the int32 range", ApplyFn(Pow, [ Lit(Int 2); Lit(Int 31) ])
      "the week before the first day", ApplyFn(DateTrunc, [ Lit(Str "week"); Lit(Date "0000-01-01") ])
      "not of a number", Not(Lit(Int 1))
      "coalesce of two types", Coalesce [ Lit(Int 1); Lit(Str "a") ]
      "a case of two types", Case([ Lit(Bool true), Lit(Int 1) ], Lit(Str "a"))
      "a list of another type", InList(Col "x", [ Lit(Str "a") ])
      "a contains over numbers", Binary(Contains, Col "x", Lit(Int 1)) ]

let private fitSpec (family: FitFamily) (link: FitLink) : FitSpec =
    { Response = "y"
      Predictors = [ "x", Col "x" ]
      Intercept = true
      GroupBy = []
      Weights = None
      Offset = None
      Ridge = None
      Family = family
      Link = link
      Control =
        { MaxIter = Slot.Lit 50
          Tol = Slot.Lit 1e-8 }
      Output = FitOutput.Coefficients
      StdErrors = FitStdErrors.Classical }

let private gaussian = fitSpec FitFamily.Gaussian FitLink.Identity

let private kmeansSpec: KMeansSpec =
    { GroupBy = []
      Features = [ "x", Col "x"; "y", Col "y" ]
      Standardise = false
      K = Slot.Lit 2
      Restarts = 1
      MaxIterations = 25
      Seed = Slot.Lit 11L
      Silhouette = false
      Output = KMeansOutput.Assignments }

let private bootstrapSpec (aggs: Agg list) : BootstrapSpec =
    { GroupBy = []
      Cluster = None
      Replicates = Slot.Lit 3
      Seed = Slot.Lit 7L
      Aggregates = aggs
      Level = None
      Output = BootstrapOutput.Summary }

let private predictOf (fit: FitSpec) =
    Predict
        { Fit = fit
          Model = PredictModel.Training(Embedded exprTable)
          Scale = PredictScale.Response
          Interval = None }

let private expressionProbes () : Probe seq =
    seq {
        for what, e in refusingExprs do
            let probe cards steps =
                { Cards = cards
                  What = what
                  Steps = steps
                  Input = exprTable }

            yield probe [ step "filter" ] [ Filter e ]
            yield probe [ step "filter" ] [ Filter(Binary(Gt, e, Lit(Int 0))) ]
            yield probe [ step "derive" ] [ Derive("z", e) ]

            yield
                probe
                    [ step "kmeans" ]
                    [ KMeans
                          { kmeansSpec with
                              Features = [ "e", e; "x", Col "x" ] } ]

            yield
                probe
                    [ step "fit" ]
                    [ Fit
                          { gaussian with
                              Predictors = [ "x", Col "x"; "e", e ] } ]

            yield probe [ step "fit" ] [ Fit { gaussian with Offset = Some e } ]

            yield
                probe
                    [ step "predict" ]
                    [ predictOf
                          { gaussian with
                              Predictors = [ "x", Col "x"; "e", e ] } ]

            yield
                probe
                    [ step "define"; step "derive" ]
                    [ Define { Name = "f"; Params = []; Body = e }; Derive("z", Call("f", [])) ]

            yield
                probe
                    [ step "define"; step "derive" ]
                    [ Define
                          { Name = "f"
                            Params = [ { Name = "a"; Default = None } ]
                            Body = Binary(Add, Arg "a", e) }
                      Derive("z", Call("f", [ Col "x" ])) ]
    }

// ── the definitions ────────────────────────────────────────────────────────────────────────────────

let private defineProbes () : Probe seq =
    let probe what steps =
        { Cards = [ step "define" ]
          What = what
          Steps = steps
          Input = exprTable }

    let def name ps body =
        Define
            { Name = name
              Params = ps |> List.map (fun (n, d) -> { Name = n; Default = d })
              Body = body }

    // Each definition calls the one before it twice: the expansion doubles at every level.
    let doubling n =
        [ yield def "f0" [ "a", None ] (Arg "a")
          for k in 1..n do
              let previous = Call(sprintf "f%d" (k - 1), [ Arg "a" ])
              yield def (sprintf "f%d" k) [ "a", None ] (Binary(Add, previous, previous)) ]

    seq {
        yield probe "a definition that calls itself" [ def "f" [] (Call("f", [])); Derive("z", Call("f", [])) ]

        yield
            probe
                "two definitions that call each other"
                [ def "f" [] (Call("g", []))
                  def "g" [] (Call("f", []))
                  Derive("z", Call("f", [])) ]

        yield
            probe "a definition named twice" [ def "f" [] (Col "x"); def "f" [] (Col "y"); Derive("z", Call("f", [])) ]

        yield probe "a call with too many arguments" [ def "f" [] (Col "x"); Derive("z", Call("f", [ Col "x" ])) ]
        yield probe "a call with too few arguments" [ def "f" [ "a", None ] (Arg "a"); Derive("z", Call("f", [])) ]

        yield
            probe
                "a body reading another argument"
                [ def "f" [ "a", None ] (Arg "b"); Derive("z", Call("f", [ Col "x" ])) ]

        yield
            probe
                "a default bound to no parameter"
                [ def "f" [ "a", Some(Slot.Param "nope") ] (Arg "a")
                  Derive("z", Call("f", [])) ]

        yield
            probe
                "a parameter named twice"
                [ def "f" [ "a", None; "a", None ] (Arg "a")
                  Derive("z", Call("f", [ Col "x"; Col "x" ])) ]

        yield probe "a definition that is never called" [ def "f" [] (Call("nope", [])) ]

        for n in [ 4; 8; 9; 16 ] do
            yield
                probe
                    (sprintf "a call expanding to 2^%d" n)
                    (doubling n @ [ Derive("z", Call(sprintf "f%d" n, [ Col "x" ])) ])
    }

// ── the slots ──────────────────────────────────────────────────────────────────────────────────────

let private intSlots: Slot<int> list =
    [ Slot.Lit 0
      Slot.Lit 1
      Slot.Lit -1
      Slot.Lit Int32.MaxValue
      Slot.Param "nope"
      Slot.Param "pStr"
      Slot.Param "pLong"
      Slot.Param "pFloat"
      Slot.Param "pNeg"
      Slot.Param "pInt"
      Slot.Param "pBig" ]

/// The integer slots a count of work reads: every kind of binding, and no count so large the work never ends.
let private boundedSlots: Slot<int> list =
    intSlots
    |> List.filter (fun s -> s <> Slot.Lit Int32.MaxValue && s <> Slot.Param "pBig")

let private longSlots: Slot<int64> list =
    [ Slot.Lit 0L
      Slot.Lit Int64.MinValue
      Slot.Lit Int64.MaxValue
      Slot.Param "nope"
      Slot.Param "pStr"
      Slot.Param "pLong"
      Slot.Param "pInt"
      Slot.Param "pFloat" ]

let private floatSlots: Slot<float> list =
    [ Slot.Lit 0.0
      Slot.Lit -1.0
      Slot.Lit 1e-8
      Slot.Lit nan
      Slot.Lit infinity
      Slot.Param "nope"
      Slot.Param "pStr"
      Slot.Param "pFloat"
      Slot.Param "pInt"
      Slot.Param "pLong" ]

let private slotProbes () : Probe seq =
    let probe card what steps =
        { Cards = [ step card ]
          What = what
          Steps = steps
          Input = exprTable }

    seq {
        for n in intSlots do
            for o in intSlots do
                yield probe "limit" (sprintf "limit %A offset %A" n o) [ Limit(n, o) ]

        for key in
            [ Slot.Lit "x"
              Slot.Lit "s"
              Slot.Param "nope"
              Slot.Param "pInt"
              Slot.Param "pStr"
              Slot.Param "pLong" ] do
            for dir in [ SortDir.Asc; SortDir.Desc ] do
                yield probe "sort" (sprintf "sort by %A" key) [ Sort [ key, dir ] ]

        yield probe "sort" "sort by nothing" [ Sort [] ]

        for k in intSlots do
            yield probe "kmeans" (sprintf "kmeans k %A" k) [ KMeans { kmeansSpec with K = k } ]

        for n in [ -1; 0; 1; 3 ] do
            yield probe "kmeans" (sprintf "kmeans restarts %d" n) [ KMeans { kmeansSpec with Restarts = n } ]
            yield probe "kmeans" (sprintf "kmeans iterations %d" n) [ KMeans { kmeansSpec with MaxIterations = n } ]

        for s in longSlots do
            yield probe "kmeans" (sprintf "kmeans seed %A" s) [ KMeans { kmeansSpec with Seed = s } ]

            yield
                probe
                    "bootstrap"
                    (sprintf "bootstrap seed %A" s)
                    [ Bootstrap
                          { bootstrapSpec
                                [ { Name = "r"
                                    Fn = AggFn.Mean
                                    Of = "y"
                                    Weight = None } ] with
                              Seed = s } ]

        for r in boundedSlots do
            yield
                probe
                    "bootstrap"
                    (sprintf "bootstrap replicates %A" r)
                    [ Bootstrap
                          { bootstrapSpec
                                [ { Name = "r"
                                    Fn = AggFn.Mean
                                    Of = "y"
                                    Weight = None } ] with
                              Replicates = r } ]

        for n in boundedSlots do
            yield
                probe
                    "fit"
                    (sprintf "fit maxIter %A" n)
                    [ Fit
                          { gaussian with
                              Control = { gaussian.Control with MaxIter = n } } ]

        for t in floatSlots do
            yield
                probe
                    "fit"
                    (sprintf "fit tol %A" t)
                    [ Fit
                          { gaussian with
                              Control = { gaussian.Control with Tol = t } } ]

            yield probe "fit" (sprintf "fit ridge %A" t) [ Fit { gaussian with Ridge = Some t } ]

            yield
                probe
                    "predict"
                    (sprintf "predict level %A" t)
                    [ Predict
                          { Fit = gaussian
                            Model = PredictModel.Training(Embedded exprTable)
                            Scale = PredictScale.Response
                            Interval =
                              Some
                                  { Kind = IntervalKind.Prediction
                                    Level = t } } ]
    }

// ── the aggregates ─────────────────────────────────────────────────────────────────────────────────

/// Four rows: a value column of every type and its extremes, the weights a weighted aggregate may
/// read (ordinary, negative, huge, tiny, not finite, of another type, a decimal past the float range,
/// all zero, all null), a group, a pivot key and an order.
let private aggTable =
    let f xs =
        xs |> List.map (fun (x: float) -> Float x)

    tableOf
        [ "g", StringType, [ Str "a"; Str "a"; Str "b"; Str "b" ]
          "k", StringType, [ Str "p"; Str "q"; Str "p"; Str "q" ]
          "o", IntType, [ Int 1; Int 2; Int 3; Int 4 ]
          "i", IntType, [ Int Int32.MaxValue; Int Int32.MaxValue; Null; Int 1 ]
          "i2", IntType, [ Int Int32.MinValue; Int -1; Int 2; Int 3 ]
          "l", Int64Type, [ Int64 Int64.MaxValue; Int64 Int64.MaxValue; Null; Int64 1L ]
          "l2", Int64Type, [ Int64 Int64.MinValue; Int64 -1L; Int64 2L; Int64 3L ]
          "f", FloatType, f [ 1.7e308; 1.7e308; -1.7e308; 1.0 ]
          "fs", FloatType, [ Float nan; Float infinity; Float -infinity; Null ]
          "ft", FloatType, f [ 1e-200; 3e-200; 1e-200; 3e-200 ]
          "m", DecimalType, [ Decimal("9" + String('9', 400)); Decimal "1.5"; Null; Decimal "-2" ]
          "s", StringType, [ Str "a"; Str "b"; Null; Str "c" ]
          "b", BoolType, [ Bool true; Bool false; Null; Bool true ]
          "d", DateType, [ Date "2020-01-01"; Date "0000-01-01"; Null; Date "9999-12-31" ]
          "t", TimestampType TimeUnit.Seconds, [ Timestamp "2020-02-29T10:00:00Z"; Null; Null; Null ]
          "z", FloatType, [ Null; Null; Null; Null ]
          "w", FloatType, f [ 1.0; 2.0; 1.0; 0.0 ]
          "wn", FloatType, f [ 1.0; -2.0; 1.0; 0.0 ]
          "wh", FloatType, f [ 1e300; 1e300; 1.0; 0.0 ]
          "wt", FloatType, f [ 1e-200; 1e-200; 1e-200; 1e-200 ]
          "wnan", FloatType, f [ nan; 1.0; 1.0; 1.0 ]
          "wi", IntType, [ Int 1; Int 2; Int 1; Int 0 ]
          "wz", FloatType, f [ 0.0; 0.0; 0.0; 0.0 ] ]

let private valueColumns =
    [ "o"; "i"; "i2"; "l"; "l2"; "f"; "fs"; "ft"; "m"; "s"; "b"; "d"; "t"; "z" ]

let private weightColumns =
    [ None
      Some "w"
      Some "wn"
      Some "wh"
      Some "wt"
      Some "wnan"
      Some "wi"
      Some "wz"
      Some "m"
      Some "s"
      Some "z" ]

let private aggregateProbes () : Probe seq =
    seq {
        for f in nullary<AggFn> () do
            let id = aggId f

            for c in valueColumns do
                for w in weightColumns do
                    let a =
                        { Name = "r"
                          Fn = f
                          Of = c
                          Weight = w }

                    // The aggregate's own card is charged where the aggregate is the step's whole work, in a
                    // groupBy; a pivot's and a bootstrap's refusals of what it answers are their own.
                    let probe card steps =
                        { Cards =
                            if card = "group-by" then
                                [ step card; id ]
                            else
                                [ step card ]
                          What = sprintf "%A of %s weighted by %A" f c w
                          Steps = steps
                          Input = aggTable }

                    yield probe "group-by" [ GroupBy([], [ a ]) ]
                    yield probe "group-by" [ GroupBy([ "g" ], [ a ]) ]

                    yield
                        probe
                            "bootstrap"
                            [ Bootstrap
                                  { bootstrapSpec [ a ] with
                                      Output = BootstrapOutput.Replicates } ]

                    yield probe "bootstrap" [ Bootstrap(bootstrapSpec [ a ]) ]

                    if w.IsNone then
                        for on in [ "k"; "s"; "f"; "z" ] do
                            yield
                                probe
                                    "pivot"
                                    [ Pivot
                                          { Index = [ "g" ]
                                            On = on
                                            Values = c
                                            Agg = f } ]

        // What the steps refuse of their own.
        let mean =
            { Name = "r"
              Fn = AggFn.Mean
              Of = "o"
              Weight = None }

        let own card what steps =
            { Cards = [ step card ]
              What = what
              Steps = steps
              Input = aggTable }

        yield own "group-by" "two outputs of one name" [ GroupBy([ "g" ], [ mean; mean ]) ]
        yield own "group-by" "an output named as a key" [ GroupBy([ "g" ], [ { mean with Name = "g" } ]) ]
        yield own "group-by" "a key of every type" [ GroupBy([ "f"; "fs"; "s"; "b"; "d"; "t"; "z"; "m" ], [ mean ]) ]
        yield own "bootstrap" "no aggregate" [ Bootstrap(bootstrapSpec []) ]

        for level in [ Some 0.0; Some 1.0; Some -1.0; Some nan; Some 0.9 ] do
            yield
                own
                    "bootstrap"
                    (sprintf "level %A" level)
                    [ Bootstrap
                          { bootstrapSpec [ mean ] with
                              Level = level } ]

        for cluster in [ "g"; "z"; "f"; "s"; "nope" ] do
            yield
                own
                    "bootstrap"
                    (sprintf "cluster %s" cluster)
                    [ Bootstrap
                          { bootstrapSpec [ mean ] with
                              Cluster = Some cluster } ]

        for index, on in [ [ "g" ], "g"; [], "k"; [ "k" ], "g" ] do
            yield
                own
                    "pivot"
                    (sprintf "pivot %A on %s" index on)
                    [ Pivot
                          { Index = index
                            On = on
                            Values = "o"
                            Agg = AggFn.Sum } ]
    }

// ── the window functions ───────────────────────────────────────────────────────────────────────────

let private windowFns: WindowFn list =
    nullary<WindowFn> ()
    @ [ for b in [ 0; -1; 1; 2; Int32.MaxValue ] -> WindowFn.NTile b ]

let private windowProbes () : Probe seq =
    seq {
        for f in windowFns do
            for c in valueColumns do
                for partition in [ []; [ "g" ] ] do
                    for order in [ [ "o", SortDir.Asc ]; []; [ c, SortDir.Desc ] ] do
                        yield
                            { Cards = [ step "window"; windowId f ]
                              What = sprintf "%A of %s by %A over %A" f c partition order
                              Steps =
                                [ Window
                                      { PartitionBy = partition
                                        OrderBy = order
                                        Fn = f
                                        Of = c
                                        As = "r" } ]
                              Input = aggTable }

        yield
            { Cards = [ step "window" ]
              What = "a window written over a column it has"
              Steps =
                [ Window
                      { PartitionBy = []
                        OrderBy = [ "o", SortDir.Asc ]
                        Fn = WindowFn.RowNumber
                        Of = "o"
                        As = "o" } ]
              Input = aggTable }
    }

// ── the fits ───────────────────────────────────────────────────────────────────────────────────────

let private families: FitFamily list =
    [ FitFamily.Gaussian
      FitFamily.Poisson
      FitFamily.Gamma
      FitFamily.QuasiPoisson
      FitFamily.Binomial
      FitFamily.QuasiBinomial
      FitFamily.InverseGaussian ]
    @ [ for p in [ 0.0; 0.5; 0.999; 1.0; 1.5; 2.0; 3.0; -1.0; nan; infinity ] -> FitFamily.Tweedie p ]
    @ [ for t in [ None; Some 0.0; Some -1.0; Some 1.0; Some nan; Some infinity ] -> FitFamily.NegativeBinomial t ]

/// Eight rows of responses of every domain a family reads: any real, counts, zeros, proportions,
/// binary, separated, negative, huge and constant.
let private fitTable =
    let f xs =
        xs |> List.map (fun (x: float) -> Float x)

    tableOf
        [ "x", FloatType, f [ 1.0; 2.0; 3.0; 4.0; 5.0; 6.0; 7.0; 8.0 ]
          "y", FloatType, f [ 2.0; 3.0; 5.0; 4.0; 7.0; 8.0; 8.0; 11.0 ]
          "count", FloatType, f [ 0.0; 1.0; 2.0; 1.0; 3.0; 2.0; 5.0; 4.0 ]
          "share", FloatType, f [ 0.1; 0.2; 0.25; 0.4; 0.5; 0.6; 0.8; 0.9 ]
          "binary", FloatType, f [ 0.0; 1.0; 0.0; 1.0; 1.0; 0.0; 1.0; 1.0 ]
          "separated", FloatType, f [ 0.0; 0.0; 0.0; 0.0; 1.0; 1.0; 1.0; 1.0 ]
          "negative", FloatType, f [ -1.0; 2.0; -3.0; 4.0; -5.0; 6.0; -7.0; 8.0 ]
          "fraction", FloatType, f [ 0.5; 1.5; 2.5; 3.5; 4.5; 5.5; 6.5; 7.5 ]
          "huge", FloatType, f [ 1e300; 2e300; 3e300; 4e300; 5e300; 6e300; 7e300; 8e300 ]
          "constant", FloatType, f [ 3.0; 3.0; 3.0; 3.0; 3.0; 3.0; 3.0; 3.0 ] ]

let private responses =
    [ "y"
      "count"
      "share"
      "binary"
      "separated"
      "negative"
      "fraction"
      "huge"
      "constant" ]

let private fitProbes () : Probe seq =
    seq {
        for family in families do
            for link in nullary<FitLink> () do
                for response in responses do
                    // An estimated theta answers or is refused in bounded time at any count (D14.1), so
                    // the sweep asks it of responses near the float range too.
                    yield
                        { Cards = [ step "fit"; familyId family; linkId link ]
                          What = sprintf "fit %A under %A of %s" family link response
                          Steps =
                            [ Fit
                                  { fitSpec family link with
                                      Response = response } ]
                          Input = fitTable }

        // What the fit and predict steps refuse of their own.
        let own card what steps =
            { Cards = [ step card ]
              What = what
              Steps = steps
              Input = exprTable }

        for output in nullary<FitOutput> () do
            for errors in nullary<FitStdErrors> () do
                yield
                    own
                        "fit"
                        (sprintf "fit %A %A" output errors)
                        [ Fit
                              { gaussian with
                                  Output = output
                                  StdErrors = errors } ]

        for w in [ "x"; "s"; "m"; "nope" ] do
            yield own "fit" (sprintf "fit weighted by %s" w) [ Fit { gaussian with Weights = Some w } ]

        for r in [ "s"; "m"; "o" ] do
            yield own "fit" (sprintf "fit of response %s" r) [ Fit { gaussian with Response = r } ]

        yield
            own
                "fit"
                "fit with no term"
                [ Fit
                      { gaussian with
                          Predictors = []
                          Intercept = false } ]

        yield own "fit" "fit grouped" [ Fit { gaussian with GroupBy = [ "g" ] } ]

        yield
            own
                "fit"
                "fit of a collinear predictor"
                [ Fit
                      { gaussian with
                          Predictors = [ "x", Col "x"; "x2", Col "x" ] } ]

        yield
            own
                "fit"
                "fit of a date predictor"
                [ Fit
                      { gaussian with
                          Predictors = [ "x", Lit(Date "2020-01-01") ] } ]

        for source in [ Embedded exprTable; Ref "nope"; Embedded oneRow ] do
            for scale in nullary<PredictScale> () do
                yield
                    own
                        "predict"
                        (sprintf "predict from %A" source)
                        [ Predict
                              { Fit = gaussian
                                Model = PredictModel.Training source
                                Scale = scale
                                Interval = None } ]

                yield
                    own
                        "predict"
                        (sprintf "predict from coefficients %A" source)
                        [ Predict
                              { Fit = gaussian
                                Model = PredictModel.Coefficients source
                                Scale = scale
                                Interval = None } ]

        for family in families do
            for link in [ FitLink.Identity; FitLink.Log ] do
                for kind in nullary<IntervalKind> () do
                    yield
                        own
                            "predict"
                            (sprintf "predict %A under %A, interval %A" family link kind)
                            [ Predict
                                  { Fit = fitSpec family link
                                    Model = PredictModel.Training(Embedded exprTable)
                                    Scale = PredictScale.Response
                                    Interval = Some { Kind = kind; Level = Slot.Lit 0.95 } } ]
    }

// ── the kmeans features ────────────────────────────────────────────────────────────────────────────

let private kmeansProbes () : Probe seq =
    let probe what spec input =
        { Cards = [ step "kmeans" ]
          What = what
          Steps = [ KMeans spec ]
          Input = input }

    seq {
        for c in valueColumns do
            yield
                probe
                    (sprintf "kmeans over %s" c)
                    { kmeansSpec with
                        Features = [ "a", Col c ] }
                    aggTable

            yield
                probe
                    (sprintf "kmeans over %s, standardised" c)
                    { kmeansSpec with
                        Features = [ "a", Col c ]
                        Standardise = true }
                    aggTable

        yield probe "kmeans with no feature" { kmeansSpec with Features = [] } exprTable

        yield
            probe
                "kmeans with a feature named twice"
                { kmeansSpec with
                    Features = [ "a", Col "x"; "a", Col "y" ] }
                exprTable

        yield
            probe
                "kmeans grouped past its rows"
                { kmeansSpec with
                    GroupBy = [ "g" ]
                    K = Slot.Lit 5 }
                exprTable

        yield probe "kmeans over an empty table" kmeansSpec (tableOf [ "x", FloatType, []; "y", FloatType, [] ])

        for output in nullary<KMeansOutput> () do
            for silhouette in [ true; false ] do
                yield
                    probe
                        (sprintf "kmeans %A" output)
                        { kmeansSpec with
                            Output = output
                            Silhouette = silhouette }
                        exprTable
    }

/// The downsampling steps (Phase 852): every slot binding of the threshold and the bucket count, an
/// ordering and a value of each column type, a withheld column of each, an ordering that decreases, and
/// an ordering or a value that is not finite.
let private downsampleProbes () : Probe seq =
    let lttb spec input =
        { Cards = [ step "lttb" ]
          What = sprintf "lttb %A" spec
          Steps = [ Lttb spec ]
          Input = input }

    let envelope spec input =
        { Cards = [ step "envelope-bin" ]
          What = sprintf "envelopeBin %A" spec
          Steps = [ EnvelopeBin spec ]
          Input = input }

    let both x y withheld input =
        [ lttb
              { LttbSpec.create x y 3 with
                  Withheld = withheld }
              input
          envelope
              { EnvelopeBinSpec.create x y 2 with
                  Withheld = withheld }
              input ]

    let unordered =
        tableOf
            [ "x", FloatType, [ Float 1.0; Float 3.0; Float 2.0 ]
              "y", FloatType, [ Float 1.0; Float 2.0; Float 3.0 ] ]

    let notFinite =
        tableOf
            [ "x", FloatType, [ Float 1.0; Float 2.0; Float infinity ]
              "y", FloatType, [ Float 1.0; Float nan; Float 3.0 ] ]

    seq {
        for n in intSlots do
            yield
                lttb
                    { LttbSpec.create "x" "y" 3 with
                        Threshold = n }
                    exprTable

            yield
                envelope
                    { EnvelopeBinSpec.create "x" "y" 1 with
                        Buckets = n }
                    exprTable

        for c in [ "x"; "o"; "s"; "m"; "g"; "nope" ] do
            yield! both c "y" None exprTable
            yield! both "x" c None exprTable
            yield! both "x" "y" (Some c) exprTable

        yield! both "x" "y" None unordered
        yield! both "x" "y" None notFinite
        yield! both "y" "x" None notFinite
        yield! both "x" "y" None (tableOf [ "x", FloatType, []; "y", FloatType, [] ])
    }

// ── the table steps ────────────────────────────────────────────────────────────────────────────────

let private tableProbes () : Probe seq =
    let other =
        tableOf
            [ "x", StringType, [ Str "a" ]
              "y", FloatType, [ Float 1.0 ]
              "len", FloatType, [ Float 1.0 ]
              "dur", FloatType, [ Float 1.0 ] ]
        |> withUnits [ "len", "s"; "dur", "m" ]

    let renamed = tableOf [ "q", FloatType, [ Float 1.0 ] ]

    // The same names as the input's, one of them of another type, or in another unit.
    let retyped =
        { exprTable with
            Schema =
                exprTable.Schema
                |> List.map (fun f -> if f.Name = "o" then Field.create "o" StringType else f)
            Columns =
                exprTable.Columns
                |> List.mapi (fun i c ->
                    if exprTable.Schema[i].Name = "o" then
                        match Column.ofCells "o" StringType (List.replicate 8 (Str "o")) with
                        | Ok c -> c
                        | Error e -> failwithf "%A" e
                    else
                        c) }

    let reunited = exprTable |> withUnits [ "len", "s" ]

    let sources =
        [ Embedded exprTable
          Embedded other
          Embedded renamed
          Embedded retyped
          Embedded reunited
          Ref "nope" ]

    let probe card what steps =
        { Cards = [ step card ]
          What = what
          Steps = steps
          Input = exprTable }

    seq {
        for source in sources do
            for kind in nullary<JoinKind> () do
                for keys in [ []; [ "x", "x" ]; [ "x", "y" ]; [ "len", "len" ]; [ "x", "nope" ] ] do
                    yield probe "join" (sprintf "join %A on %A" kind keys) [ Join(source, keys, kind) ]

            yield probe "union" "union" [ Union source ]
            yield probe "intersect" "intersect" [ Intersect source ]
            yield probe "except" "except" [ Except source ]

        for columns in [ [ "x", "x"; "y", "x" ]; [ "x", "a"; "x", "b" ]; []; [ "nope", "a" ] ] do
            yield probe "project" (sprintf "project %A" columns) [ Project columns ]

        for ids, values in
            [ [ "g" ], [ "x"; "y" ]
              [ "g" ], [ "x"; "s" ]
              [ "g" ], [ "len"; "dur" ]
              [ "g" ], [ "x"; "m" ]
              [ "g" ], []
              [], [ "x" ]
              [ "x" ], [ "x" ] ] do
            yield probe "unpivot" (sprintf "unpivot %A %A" ids values) [ Unpivot(ids, values) ]

        yield
            probe
                "unpivot"
                "unpivot over a column named variable"
                [ Project [ "x", "variable"; "y", "y" ]; Unpivot([ "variable" ], [ "y" ]) ]

        yield probe "distinct" "distinct" [ Distinct ]
    }

// ── the sweep ──────────────────────────────────────────────────────────────────────────────────────

// ── seeded random inputs, by class ─────────────────────────────────────────────────────────────────

/// Fits under every admitted family and link (a fixed theta: an estimated one at large counts is held by
/// its own limit test, which also pins the not-converged refusals with theta fixed), over seven rows whose predictor and response are drawn at magnitudes from the
/// least subnormal to the largest float in both directions, with and without weights, offsets and an
/// intercept, under every output and either standard error. A predict refits a third of them.
let private randomFitProbes () : Probe list =
    let rng = Random 6234
    let pick (xs: 'a[]) = xs[rng.Next xs.Length]

    let magnitudes =
        [| 1.0
           10.0
           1e3
           1e-3
           1e6
           1e98
           1e-101
           1e100
           1e-100
           1e154
           1e-154
           1e300
           1e-300
           1.7e308
           5e-324 |]

    let families =
        [ FitFamily.Gaussian
          FitFamily.Poisson
          FitFamily.Gamma
          FitFamily.QuasiPoisson
          FitFamily.Binomial
          FitFamily.QuasiBinomial
          FitFamily.InverseGaussian
          FitFamily.Tweedie 1.5
          FitFamily.Tweedie 3.0
          FitFamily.Tweedie -1.0
          FitFamily.Tweedie 0.0
          FitFamily.NegativeBinomial(Some 1.0)
          FitFamily.NegativeBinomial(Some 1e-300)
          FitFamily.NegativeBinomial(Some 1e300) ]

    [ for family in families do
          for link in nullary<FitLink> () do
              for _ in 1..30 do
                  let n = rng.Next(1, 8)
                  let ym, xm = pick magnitudes, pick magnitudes
                  let kind = rng.Next 8

                  let y () =
                      let v =
                          match kind with
                          | 0 -> Math.Floor(rng.NextDouble() * 10.0 * ym)
                          | 1 -> rng.NextDouble() * ym
                          | 2 -> if rng.Next 2 = 0 then 0.0 else 1.0
                          | 3 -> (rng.NextDouble() - 0.5) * ym
                          | 4 -> rng.NextDouble()
                          | 5 -> 0.0
                          | 6 -> ym
                          | _ -> pick [| 0.0; 1.0; ym; 1.0 / ym; 5e-324; Double.MaxValue |]

                      if Double.IsFinite v then v else Double.MaxValue

                  let table =
                      tableOf
                          [ "x", FloatType, [ for _ in 1..n -> Float((rng.NextDouble() - 0.5) * xm) ]
                            "y", FloatType, [ for _ in 1..n -> Float(y ()) ]
                            "w", FloatType, [ for _ in 1..n -> Float(pick [| 1.0; 1.0; 2.0; 0.0; 1e300; 1e-300 |]) ] ]

                  let spec =
                      { fitSpec family link with
                          Intercept = rng.Next 4 > 0
                          Weights = if rng.Next 4 = 0 then Some "w" else None
                          Offset = if rng.Next 6 = 0 then Some(Col "x") else None
                          Control =
                              { MaxIter = Slot.Lit(pick [| 1; 25; 100 |])
                                Tol = Slot.Lit 1e-8 }
                          Output = pick (Array.ofList (nullary<FitOutput> ()))
                          StdErrors = pick [| FitStdErrors.Classical; FitStdErrors.HC3 |] }

                  let what = sprintf "a random fit %A under %A over %A" family link table

                  yield
                      { Cards = [ step "fit"; familyId family; linkId link ]
                        What = what
                        Steps = [ Fit spec ]
                        Input = table }

                  if rng.Next 3 = 0 then
                      yield
                          { Cards = [ step "predict" ]
                            What = "a predict of " + what
                            Steps =
                              [ Predict
                                    { Fit = spec
                                      Model = PredictModel.Training(Embedded table)
                                      Scale = pick (Array.ofList (nullary<PredictScale> ()))
                                      Interval =
                                        if rng.Next 2 = 0 then
                                            Some
                                                { Kind = pick (Array.ofList (nullary<IntervalKind> ()))
                                                  Level = Slot.Lit(pick [| 0.9; 0.0; 1.0; 1.0 - 1e-16 |]) }
                                        else
                                            None } ]
                            Input = table } ]

/// Random tables, one to three columns drawn from six names that collide with what the steps write
/// (`variable`, `value`, `a_right`), every column type with its extremes and nulls, zero to four rows,
/// through every relational step with names, keys and aggregates drawn from the same six.
let private randomRelationalProbes () : Probe list =
    let rng = Random 6235
    let pick (xs: 'a[]) = xs[rng.Next xs.Length]

    let columnTypes: (ColumnType * Cell[])[] =
        [| IntType, [| Int 1; Int 2; Null; Int Int32.MaxValue; Int Int32.MinValue |]
           Int64Type, [| Int64 1L; Int64 Int64.MaxValue; Null |]
           FloatType, [| Float 1.0; Float nan; Float infinity; Float 1e308; Null; Float -0.0 |]
           StringType, [| Str "a"; Str ""; Null; Str "variable"; Str "b" |]
           BoolType, [| Bool true; Null |]
           DateType, [| Date "2020-01-01"; Null |]
           DecimalType, [| Decimal "1.5"; Decimal "99999999999999999999999999999"; Null |]
           TimestampType TimeUnit.Seconds, [| Timestamp "2020-03-01T10:00:00Z"; Null |] |]

    let names = [| "a"; "b"; "c"; "variable"; "value"; "a_right" |]
    let name () = pick names
    let aggs = Array.ofList (nullary<AggFn> ())
    let windowFns = Array.ofList windowFns

    let randomTable () =
        let k = rng.Next(1, 4)
        let chosen = names |> Array.sortBy (fun _ -> rng.Next()) |> Array.take k
        let rows = rng.Next(0, 5)

        tableOf
            [ for n in chosen ->
                  let t, values = pick columnTypes
                  n, t, [ for _ in 1..rows -> pick values ] ]

    let some (t: Table) =
        t.Schema |> List.map _.Name |> List.filter (fun _ -> rng.Next 2 = 0)

    let agg () =
        { Name = name ()
          Fn = pick aggs
          Of = name ()
          Weight = if rng.Next 2 = 0 then Some(name ()) else None }

    [ for _ in 1..20000 do
          let t, u = randomTable (), randomTable ()

          let card, transform =
              match rng.Next 15 with
              | 0 ->
                  "join",
                  Join(
                      Embedded u,
                      [ for _ in 1 .. rng.Next 3 -> name (), name () ],
                      pick (Array.ofList (nullary<JoinKind> ()))
                  )
              | 1 -> "union", Union(Embedded u)
              | 2 -> "intersect", Intersect(Embedded u)
              | 3 -> "except", Except(Embedded u)
              | 4 -> "unpivot", Unpivot(some t, some t)
              | 5 -> "distinct", Distinct
              | 6 -> "project", Project [ for _ in 1 .. rng.Next 4 -> name (), name () ]
              | 7 ->
                  "pivot",
                  Pivot
                      { Index = some t
                        On = name ()
                        Values = name ()
                        Agg = pick aggs }
              | 8 -> "group-by", GroupBy(some t, [ for _ in 1 .. rng.Next 3 -> agg () ])
              | 9 ->
                  "limit",
                  Limit(
                      Slot.Lit(pick [| 0; -1; Int32.MaxValue; Int32.MinValue |]),
                      Slot.Lit(pick [| 0; -1; Int32.MaxValue; Int32.MinValue |])
                  )
              | 10 ->
                  "sort", Sort [ for _ in 1 .. rng.Next 3 -> Slot.Lit(name ()), pick [| SortDir.Asc; SortDir.Desc |] ]
              | 11 ->
                  "window",
                  Window
                      { PartitionBy = some t
                        OrderBy = [ for c in some t -> c, SortDir.Asc ]
                        Fn = pick windowFns
                        Of = name ()
                        As = name () }
              | 12 -> "derive", Derive(name (), Col(name ()))
              | 13 -> "filter", Filter(Binary(Eq, Col(name ()), Col(name ())))
              | _ ->
                  "bootstrap",
                  Bootstrap
                      { GroupBy = some t
                        Cluster = if rng.Next 2 = 0 then Some(name ()) else None
                        Replicates = Slot.Lit(pick [| 0; 2 |])
                        Seed = Slot.Lit 1L
                        Aggregates = [ for _ in 1 .. rng.Next 3 -> agg () ]
                        Level = pick [| None; Some 0.9; Some 1.0 |]
                        Output = pick (Array.ofList (nullary<BootstrapOutput> ())) }

          yield
              { Cards = [ step card ]
                What = sprintf "a random %s: %A over %A" card transform (t.Schema |> List.map (fun f -> f.Name, f.Type))
                Steps = [ transform ]
                Input = t } ]

/// The classes a seeded probe of the cards found (review of fuaran-core#623), each pinned once so
/// the reach does not rest on a draw.
let private foundProbes () : Probe list =
    let fit family link (ys: float list) (xs: float list) =
        { Cards = [ step "fit"; familyId family; linkId link ]
          What = sprintf "fit %A under %A over %A, %A" family link ys xs
          Steps = [ Fit(fitSpec family link) ]
          Input = tableOf [ "x", FloatType, xs |> List.map Float; "y", FloatType, ys |> List.map Float ] }

    [ fit FitFamily.Poisson FitLink.Log [ 0.0; 0.0; 0.0 ] [ 1e98; 5e98; 1e99 ]
      fit FitFamily.QuasiPoisson FitLink.Log [ 0.0; 0.0; 0.0 ] [ 1e98; 5e98; 1e99 ]
      fit FitFamily.QuasiPoisson FitLink.Sqrt [ 1.0; 5e-324; Double.MaxValue ] [ 1.0; 2.0; 3.0 ]
      fit FitFamily.InverseGaussian FitLink.Identity [ 5e-324; 5e-324; 5e-324 ] [ 1e-101; 2e-101; 3e-101 ]
      { Cards = [ step "pivot" ]
        What = "an on value that names an index column"
        Steps =
          [ Pivot
                { Index = [ "k" ]
                  On = "g"
                  Values = "v"
                  Agg = AggFn.Sum } ]
        Input =
          tableOf
              [ "k", StringType, [ Str "p"; Str "q" ]
                "g", StringType, [ Str "k"; Str "z" ]
                "v", IntType, [ Int 1; Int 2 ] ] } ]

let private probes () : Probe list =
    [ yield! scalarProbes ()
      yield! expressionProbes ()
      yield! defineProbes ()
      yield! slotProbes ()
      yield! aggregateProbes ()
      yield! windowProbes ()
      yield! fitProbes ()
      yield! kmeansProbes ()
      yield! downsampleProbes ()
      yield! tableProbes ()
      yield! randomFitProbes ()
      yield! randomRelationalProbes ()
      yield! foundProbes () ]

/// How long the whole sweep may take: a probe still running then never answers, which is a finding.
let private bound = TimeSpan.FromMinutes 5.0

/// Every probe and its outcome, run once, in parallel (the evaluator is a pure function).
let private outcomes: Lazy<(Probe * Outcome) list> =
    lazy
        (let ps = probes () |> Array.ofList
         let tasks = ps |> Array.map (fun p -> Threading.Tasks.Task.Run(fun () -> run p))

         Threading.Tasks.Task.WaitAll(tasks |> Array.map (fun t -> t :> Threading.Tasks.Task), bound)
         |> ignore

         [ for i in 0 .. ps.Length - 1 ->
               if tasks[i].IsCompleted then
                   ps[i], tasks[i].Result
               else
                   ps[i], Threw(TimeoutException "no answer within the sweep's bound") ])

let private refusalsOf (id: string) : Set<string> =
    match PipelineCards.card id with
    | Some c -> c.Signature.Refusals |> List.map _.Name |> set
    | None -> Set.empty

/// Each card's refusals the outcomes reached, and each (card, refusal) answered that the card does not
/// name, with the first probe that answered it. `UnknownColumn` is the format's own refusal, answered
/// before a call; no card names it. An exception is never admitted: the evaluator refuses by name.
let private sweepOver (results: (Probe * Outcome) seq) (named: string -> Set<string>) =
    let reached = Dictionary<string, HashSet<string>>()
    let unnamed = Dictionary<string * string, string>()

    let reach card name =
        match reached.TryGetValue card with
        | true, s -> s.Add name |> ignore
        | false, _ -> reached[card] <- HashSet [ name ]

    for p, outcome in results do
        for card in p.Cards do
            if not (reached.ContainsKey card) then
                reached[card] <- HashSet()

        match outcome with
        | Answered
        | Refused "UnknownColumn" -> ()
        | Refused name ->
            for card in p.Cards do
                reach card name

                if not ((named card).Contains name) then
                    unnamed.TryAdd((card, name), p.What) |> ignore
        | Threw e ->
            for card in p.Cards do
                unnamed.TryAdd((card, "throws " + e.GetType().Name), p.What) |> ignore

    let reachedOf card =
        match reached.TryGetValue card with
        | true, s -> Some(set s)
        | false, _ -> None

    reachedOf,
    unnamed
    |> Seq.map (fun kv -> sprintf "%s answers %s, which its card does not name (%s)" (fst kv.Key) (snd kv.Key) kv.Value)
    |> Seq.sort
    |> List.ofSeq

/// The sweep over every probe's outcome.
let private sweep (named: string -> Set<string>) = sweepOver outcomes.Value named

/// Each card the sweep does not reach, and each refusal a card names that the sweep never answers.
let private unreached (named: string -> Set<string>) =
    let reachedOf, _ = sweep named

    [ for id in cardIds do
          match reachedOf id with
          | None -> yield sprintf "%s is reached by no probe" id
          | Some got ->
              for name in named id do
                  if not (got.Contains name) then
                      yield sprintf "%s names %s, which no probe answers" id name ]

let private refusalTests =
    testList
        "every refusal the evaluator answers is one its card names"
        [ testCase "over the sweep, every refusal is named and no exception is raised"
          <| fun () ->
              let _, unnamed = sweep refusalsOf
              Expect.isEmpty unnamed (String.concat "\n" unnamed)

          testCase "every card is reached, and every refusal a card names is one the sweep answers"
          <| fun () ->
              let missed = unreached refusalsOf
              Expect.isEmpty missed (String.concat "\n" missed)

          testCase "the sweep goes red on a refusal a card leaves out"
          <| fun () ->
              let without (card: string) (name: string) (id: string) =
                  if id = card then
                      (refusalsOf id).Remove name
                  else
                      refusalsOf id

              let _, unnamed = sweep (without "compute.transform.derive" "UnpinnedClock")

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.transform.derive answers UnpinnedClock")
                  "derive's clock refusal, left out, is found"

              let _, unnamed = sweep (without "compute.scalar-fn.abs" "OverflowError")

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.scalar-fn.abs answers OverflowError")
                  "abs's overflow, left out, is found"

          testCase "the sweep goes red on an exception"
          <| fun () ->
              // The evaluator raises none over the sweep, so the case is one outcome made to throw.
              let raised =
                  { Cards = [ scalarId ScalarFn.Abs ]
                    What = "an outcome made to throw"
                    Steps = []
                    Input = oneRow },
                  Threw(OverflowException "made to throw")

              let _, unnamed = sweepOver (Seq.append outcomes.Value [ raised ]) refusalsOf

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.scalar-fn.abs answers throws OverflowException")
                  "an exception is found"

          testCase "the reach goes red on a refusal a card names and the evaluator never answers"
          <| fun () ->
              let claimed (id: string) =
                  if id = "compute.scalar-fn.abs" then
                      (refusalsOf id).Add "FitError"
                  else
                      refusalsOf id

              Expect.contains
                  (unreached claimed)
                  "compute.scalar-fn.abs names FitError, which no probe answers"
                  "a claimed refusal no probe answers is found" ]

// ── the answer types ───────────────────────────────────────────────────────────────────────────────

/// What a function answers over columns of the given types, read here by COLUMN (the derivation reads
/// literals), one row per combination of the typing's values.
let private overColumns (steps: string list -> Transform list) (types: string list) (out: string) : Typed =
    let pools =
        types
        |> List.map (fun name -> PipelineTyping.types |> List.find (fun (n, _, _) -> n = name))

    let rec product (xs: 'a list list) : 'a list list =
        match xs with
        | [] -> [ [] ]
        | h :: t ->
            [ for x in h do
                  for rest in product t -> x :: rest ]

    let names = types |> List.mapi (fun i _ -> sprintf "a%d" i)

    let got =
        product (pools |> List.map (fun (_, _, vs) -> vs))
        |> List.choose (fun values ->
            let cols =
                [ yield "o", IntType, [ Int 1; Int 2 ]
                  yield "w", FloatType, [ Float 1.0; Float 2.0 ]
                  for (n, (_, t, _)), v in List.zip (List.zip names pools) values -> n, t, [ v; v ] ]

            try
                match DataFrame.evalPipeline (steps names) (tableOf cols) with
                | Ok r ->
                    r.Schema
                    |> List.tryFind (fun f -> f.Name = out)
                    |> Option.map (fun f -> PipelineTyping.nameOf f.Type)
                | Error _ -> None
            with _ ->
                None)

    if got.IsEmpty then
        Typed.Refused
    else
        Typed.Answers(PipelineTyping.names |> List.filter (fun n -> List.contains n got))

let private typingTests =
    let ruleOf (id: string) =
        (PipelineCards.card id |> Option.get).Interpretation.Rules
        |> List.tryFind (fun r -> r.StartsWith "Answer type")

    testList
        "every function's answer types"
        [ testCase "every scalar function, over columns of every type, answers what its card states"
          <| fun () ->
              for f in nullary<ScalarFn> () do
                  let derived = PipelineTyping.scalar DataFrame.evalPipeline f

                  let read =
                      derived
                      |> List.map (fun (types, _) ->
                          types, overColumns (fun ns -> [ Derive("z", ApplyFn(f, ns |> List.map Col)) ]) types "z")

                  Expect.equal read derived (sprintf "%A by column as by literal" f)

                  Expect.equal
                      (ruleOf (scalarId f))
                      (PipelineTyping.lineOf DataFrame.evalPipeline ("ScalarFn." + nameOf f))
                      (sprintf "%A's card states the line" f)

          testCase "every aggregate, over a column of every type, answers what its card states"
          <| fun () ->
              for f in nullary<AggFn> () do
                  let weighted = PipelineTyping.weighted DataFrame.evalPipeline f

                  let read =
                      PipelineTyping.names
                      |> List.map (fun t ->
                          [ t ],
                          overColumns
                              (fun ns ->
                                  [ GroupBy(
                                        [],
                                        [ { Name = "r"
                                            Fn = f
                                            Of = ns.Head
                                            Weight = if weighted then Some "w" else None } ]
                                    ) ])
                              [ t ]
                              "r")

                  Expect.equal read (PipelineTyping.aggregate DataFrame.evalPipeline f) (sprintf "%A" f)
                  Expect.isSome (ruleOf (aggId f)) (sprintf "%A's card states its line" f)

                  Expect.equal
                      (ruleOf (aggId f))
                      (PipelineTyping.lineOf DataFrame.evalPipeline ("AggFn." + nameOf f))
                      (sprintf "%A's card states the line" f)

          testCase "every window function, over a column of every type, answers what its card states"
          <| fun () ->
              for f in nullary<WindowFn> () @ [ WindowFn.NTile 2 ] do
                  let read =
                      PipelineTyping.names
                      |> List.map (fun t ->
                          [ t ],
                          overColumns
                              (fun ns ->
                                  [ Window
                                        { PartitionBy = []
                                          OrderBy = [ "o", SortDir.Asc ]
                                          Fn = f
                                          Of = ns.Head
                                          As = "r" } ])
                              [ t ]
                              "r")

                  Expect.equal read (PipelineTyping.window DataFrame.evalPipeline f) (sprintf "%A" f)

                  Expect.equal
                      (ruleOf (windowId f))
                      (PipelineTyping.lineOf DataFrame.evalPipeline ("WindowFn." + nameOf f))
                      (sprintf "%A's card states the line" f)

          testCase "the answer types of round, floor, ceil, the roots and logarithms, and the window totals, pinned"
          <| fun () ->
              let typeOf f (arg: Cell) =
                  try
                      match DataFrame.evalPipeline [ Derive("z", ApplyFn(f, [ Lit arg ])) ] oneRow with
                      | Ok r -> PipelineTyping.nameOf (r.Schema |> List.find (fun x -> x.Name = "z")).Type
                      | Error e -> caseName e
                  with e ->
                      e.GetType().Name

              for f in [ ScalarFn.Round; ScalarFn.Floor; ScalarFn.Ceil ] do
                  Expect.equal (typeOf f (Int 3)) "float" (sprintf "%A of an int32 answers a float" f)
                  Expect.equal (typeOf f (Int64 3L)) "int64" (sprintf "%A of an int64 keeps it" f)
                  Expect.equal (typeOf f (Decimal "2.5")) "decimal" (sprintf "%A of a decimal keeps it" f)
                  Expect.equal (typeOf f (Float 2.5)) "float" (sprintf "%A of a float keeps it" f)

              for f in [ ScalarFn.Sqrt; ScalarFn.Exp; ScalarFn.Ln; ScalarFn.Log10 ] do
                  Expect.equal (typeOf f (Int64 3L)) "TypeError" (sprintf "%A refuses an int64" f)
                  Expect.equal (typeOf f (Decimal "2.5")) "TypeError" (sprintf "%A refuses a decimal" f)
                  Expect.equal (typeOf f (Int 3)) "float" (sprintf "%A of an int32 answers a float" f)

              for f in [ WindowFn.CumulSum; WindowFn.RollingSum ] do
                  let line = ruleOf (windowId f) |> Option.defaultValue ""
                  Expect.stringContains line "int32 answers float" (sprintf "%A of an int32 is a float" f)
                  Expect.stringContains line "string answers float" (sprintf "%A of a string is a float" f) ]

// ── the limits the cards state, each from both sides ──────────────────────────────────────────────

let private answer (steps: Transform list) (t: Table) (col: string) : Result<Cell list, string> =
    match DataFrame.evalPipeline steps t with
    | Ok r ->
        match Table.tryColumn col r with
        | Some c -> Ok(Column.toCells c)
        | None -> Error "no column"
    | Error e -> Error(caseName e)

let private floatTable (xs: float list) =
    tableOf [ "x", FloatType, xs |> List.map Float ]

let private scalarOf (f: ScalarFn) (args: Cell list) =
    answer [ Derive("z", ApplyFn(f, args |> List.map Lit)) ] oneRow "z"
    |> Result.map List.head

let private aggOf (fn: AggFn) (weights: float list option) (xs: float list) =
    let t =
        match weights with
        | Some ws -> tableOf [ "x", FloatType, xs |> List.map Float; "w", FloatType, ws |> List.map Float ]
        | None -> floatTable xs

    answer
        [ GroupBy(
              [],
              [ { Name = "r"
                  Fn = fn
                  Of = "x"
                  Weight = weights |> Option.map (fun _ -> "w") } ]
          ) ]
        t
        "r"
    |> Result.map List.head

let private weightedAgg (fn: AggFn) : Agg =
    { Name = "r"
      Fn = fn
      Of = "x"
      Weight = Some "w" }

let private effectiveNOf = weightedAgg AggFn.EffectiveN

/// The effective sample size of one group, its values and its weights each a type and its cells.
let private effectiveN (xt: ColumnType, xs: Cell list) (wt: ColumnType, ws: Cell list) =
    answer [ GroupBy([], [ effectiveNOf ]) ] (tableOf [ "x", xt, xs; "w", wt, ws ]) "r"
    |> Result.map List.head

let private windowOf (f: WindowFn) (t: Table) =
    let n = Table.rowCount t

    let t =
        { t with
            Schema = t.Schema @ [ Field.create "o" IntType ]
            Columns =
                t.Columns
                @ [ match Column.ofCells "o" IntType [ for i in 1..n -> Int i ] with
                    | Ok c -> c
                    | Error e -> failwithf "%A" e ] }

    answer
        [ Window
              { PartitionBy = []
                OrderBy = [ "o", SortDir.Asc ]
                Fn = f
                Of = "x"
                As = "r" } ]
        t
        "r"

let private asFloat =
    function
    | Float v -> v
    | c -> failwithf "not a float: %A" c

let private limitTests =
    testList
        "each limit a card states holds, and only where it says"
        [ testCase
              "round answers the nearest whole number for every float, and the bits the old formula gave wherever it was right"
          <| fun () ->
              let half = 0.49999999999999994
              let p52 = 4503599627370496.0
              let bits (v: float) = BitConverter.DoubleToInt64Bits v
              // The rule before fuaran-core#623's fix: right everywhere but the two kinds below.
              let before (x: float) =
                  if x >= 0.0 then
                      Math.Floor(x + 0.5)
                  else
                      Math.Ceiling(x - 0.5)

              let wrongBefore (x: float) =
                  abs x = half
                  || (abs x > p52 && abs x < 2.0 * p52 && Math.Floor x = x && abs (x % 2.0) = 1.0)

              let edges =
                  [ half
                    -half
                    0.5
                    -0.5
                    0.0
                    -0.0
                    0.2
                    -0.2
                    5e-324
                    -5e-324
                    1.5
                    -1.5
                    2.5
                    -2.5
                    BitConverter.Int64BitsToDouble(bits half - 1L)
                    BitConverter.Int64BitsToDouble(bits 0.5 + 1L)
                    p52 - 1.0
                    p52 - 0.5
                    p52
                    p52 + 1.0
                    p52 + 2.0
                    p52 + 3.0
                    2.0 * p52 - 1.0
                    2.0 * p52
                    2.0 * p52 + 2.0
                    -(p52 + 1.0)
                    -(2.0 * p52 - 1.0)
                    1e300
                    -1e300
                    Double.MaxValue
                    -Double.MaxValue
                    Double.PositiveInfinity
                    Double.NegativeInfinity ]

              let rng = Random 623

              let sample =
                  [ for _ in 1..20000 ->
                        let scale = Math.Pow(2.0, float (rng.Next(-60, 60)))
                        (rng.NextDouble() - 0.5) * 2.0 * scale ]
                  @ [ for _ in 1..2000 -> p52 + float (rng.Next(0, 1 <<< 30)) ]
                  @ [ for _ in 1..2000 -> -(p52 + float (rng.Next(0, 1 <<< 30))) ]
                  @ [ for _ in 1..2000 -> float (rng.Next(-1000, 1000)) + 0.5 ]

              let xs = edges @ sample

              let rounded =
                  match answer [ Derive("z", ApplyFn(ScalarFn.Round, [ Col "x" ])) ] (floatTable xs) "z" with
                  | Ok cs -> cs |> List.map asFloat
                  | Error e -> failwith e

              for x, r in List.zip xs rounded do
                  if wrongBefore x then
                      Expect.equal
                          r
                          (Math.Round(x, MidpointRounding.AwayFromZero))
                          (sprintf "round %.17g is now its nearest" x)
                  else
                      Expect.equal (bits r) (bits (before x)) (sprintf "round %.17g answers the bits it answered" x)

                  if Double.IsFinite x then
                      Expect.equal
                          r
                          (Math.Round(x, MidpointRounding.AwayFromZero))
                          (sprintf "round %.17g is the nearest" x)

              Expect.equal (scalarOf ScalarFn.Round [ Float half ]) (Ok(Float 0.0)) "0.49999999999999994 answers 0"
              Expect.equal (scalarOf ScalarFn.Round [ Float -half ]) (Ok(Float -0.0)) "its negative answers -0"

              Expect.equal
                  (scalarOf ScalarFn.Round [ Float(p52 + 1.0) ])
                  (Ok(Float(p52 + 1.0)))
                  "2^52 + 1 answers itself"

              let zeroBits c =
                  match c with
                  | Ok(Float v) -> bits v
                  | other -> failwithf "%A" other

              Expect.equal (zeroBits (scalarOf ScalarFn.Round [ Float -0.0 ])) (bits 0.0) "-0.0 answers +0.0, as before"

              Expect.equal
                  (zeroBits (scalarOf ScalarFn.Round [ Float -0.2 ]))
                  (bits -0.0)
                  "-0.2 answers -0.0, as before"

          testCase "pow's int32 and int64 answers, and where each is refused"
          <| fun () ->
              Expect.equal (scalarOf ScalarFn.Pow [ Int 2; Int 30 ]) (Ok(Int 1073741824)) "2^30 is an int32"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int 2; Int 31 ])
                  (Error "OverflowError")
                  "2^31 leaves the int32 range"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int 2; Int -1 ])
                  (Ok(Float 0.5))
                  "a negative int32 exponent answers a float"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int64 2L; Int 62 ])
                  (Ok(Int64 4611686018427387904L))
                  "an int64 base answers an int64"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int64 2L; Int 63 ])
                  (Error "OverflowError")
                  "2^63 leaves the int64 range"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int64 2L; Int -1 ])
                  (Error "TypeError")
                  "an int64 base under a negative exponent"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Int64 2L; Float 2.0 ])
                  (Error "TypeError")
                  "an int64 base under a float"

              Expect.equal (scalarOf ScalarFn.Pow [ Int 2; Int64 2L ]) (Error "TypeError") "an int64 exponent"

              Expect.equal
                  (scalarOf ScalarFn.Pow [ Float 2.0; Int64 2L ])
                  (Error "TypeError")
                  "an int64 exponent under a float"

          testCase "abs of the least int32 and the least int64 is refused, of the next answered"
          <| fun () ->
              Expect.equal (scalarOf ScalarFn.Abs [ Int64 Int64.MinValue ]) (Error "OverflowError") "the least int64"

              Expect.equal
                  (scalarOf ScalarFn.Abs [ Int64(Int64.MinValue + 1L) ])
                  (Ok(Int64 Int64.MaxValue))
                  "the least int64 plus one"

              Expect.equal
                  (scalarOf ScalarFn.Abs [ Int(Int32.MinValue + 1) ])
                  (Ok(Int Int32.MaxValue))
                  "the least int32 plus one"

              Expect.equal
                  (scalarOf ScalarFn.Abs [ Int Int32.MinValue ])
                  (Error "OverflowError")
                  "the least int32 is refused"

          testCase "an int32 sum is refused where its total leaves the range, an int64 sum where its running total does"
          <| fun () ->
              let sumOf t cs =
                  answer
                      [ GroupBy(
                            [],
                            [ { Name = "r"
                                Fn = AggFn.Sum
                                Of = "x"
                                Weight = None } ]
                        ) ]
                      (tableOf [ "x", t, cs ])
                      "r"

              Expect.equal
                  (sumOf Int64Type [ Int64 Int64.MaxValue; Int64 0L ])
                  (Ok [ Int64 Int64.MaxValue ])
                  "the largest int64"

              Expect.equal (sumOf Int64Type [ Int64 Int64.MaxValue; Int64 1L ]) (Error "OverflowError") "one past it"

              Expect.equal
                  (sumOf Int64Type [ Int64 Int64.MaxValue; Int64 1L; Int64 -5L ])
                  (Error "OverflowError")
                  "an int64 running total past the range is refused, though the total is in range"

              Expect.equal
                  (sumOf Int64Type [ Int64 Int64.MaxValue; Int64 -5L; Int64 1L ])
                  (Ok [ Int64(Int64.MaxValue - 4L) ])
                  "the same values, reordered"

              Expect.equal
                  (sumOf IntType [ Int Int32.MaxValue; Int 1; Int -5 ])
                  (Ok [ Int 2147483643 ])
                  "an int32 total in range"

              Expect.equal
                  (sumOf IntType [ Int Int32.MaxValue; Int 1 ])
                  (Error "OverflowError")
                  "an int32 total past it"

          testCase "a float sum is refused where its running total leaves the range, though the total is in range"
          <| fun () ->
              Expect.equal
                  (aggOf AggFn.Sum None [ 1.7e308; 1.7e308; -1.7e308 ])
                  (Error "OverflowError")
                  "the running total leaves"

              Expect.equal
                  (aggOf AggFn.Sum None [ 1.7e308; -1.7e308; 1.7e308 ])
                  (Ok(Float 1.7e308))
                  "the same values, reordered"

          testCase
              "effective-n answers across the weights' whole range and over a decimal value of any size, and is refused for a decimal weight past the float range"
          <| fun () ->
              for ws, what in
                  [ [ 1.0; 1.0 ], "weights of 1"
                    [ 6e153; 6e153 ], "a total weight of 1.2e154"
                    [ 1e154; 1e154 ], "a total of 2e154, whose square leaves the range"
                    [ Double.MaxValue; Double.MaxValue ], "a total past the range"
                    [ 1e-150; 1e-150 ], "weights of 1e-150"
                    [ 1.6e-162; 1.6e-162 ], "weights of 1.6e-162, whose squares are subnormal"
                    [ 1e-200; 1e-200 ], "weights of 1e-200, whose squares are zero"
                    [ 5e-324; 5e-324 ], "the least subnormal weights" ] do
                  Expect.equal (aggOf AggFn.EffectiveN (Some ws) [ 1.0; 2.0 ]) (Ok(Float 2.0)) what

              match aggOf AggFn.EffectiveN (Some [ 1e-200; 3e-200 ]) [ 1.0; 2.0 ] with
              | Ok c -> Expect.floatClose Accuracy.veryHigh (asFloat c) 1.6 "small weights answer what their ratio does"
              | Error e -> failtestf "weights of 1e-200 and 3e-200 are refused %s" e

              let inside = Decimal("1" + String('0', 300))
              let past = Decimal("1" + String('0', 400))
              let ones = FloatType, [ Float 1.0; Float 1.0 ]
              let decimals (c: Cell) = DecimalType, [ c; Decimal "1" ]

              Expect.equal (effectiveN (decimals inside) ones) (Ok(Float 2.0)) "a decimal value in the float range"
              Expect.equal (effectiveN (decimals past) ones) (Ok(Float 2.0)) "a decimal value of 401 digits"
              Expect.equal (effectiveN ones (decimals inside)) (Ok(Float 1.0)) "a decimal weight in the float range"
              Expect.equal (effectiveN ones (decimals past)) (Error "OverflowError") "a decimal weight of 401 digits"

              // The remedy the card gives: one factor over every weight leaves the answer as it was.
              Expect.equal
                  (answer
                      [ Derive("w", Binary(Mul, Col "w", Lit(Decimal("0." + String('0', 399) + "1"))))
                        GroupBy([], [ effectiveNOf ]) ]
                      (tableOf [ "x", FloatType, snd ones; "w", DecimalType, [ past; past ] ])
                      "r")
                  (Ok [ Float 2.0 ])
                  "two weights of 401 digits, scaled by one factor"

          testCase
              "effective-n is refused for decimal text that is not a decimal, a column of no numbers, and a bad weight in any row"
          <| fun () ->
              let two = FloatType, [ Float 1.0; Float 2.0 ]
              let malformed = DecimalType, [ Decimal "abc"; Decimal "1" ]
              let refused = Error "AggError"

              Expect.equal (effectiveN malformed two) refused "a value whose text is not a decimal"
              Expect.equal (effectiveN two malformed) refused "a weight whose text is not a decimal"

              for t, c in
                  [ StringType, Str "a"
                    BoolType, Bool true
                    DateType, Date "2020-01-01"
                    TimestampType TimeUnit.Seconds, Timestamp "2020-01-01T00:00:00Z" ] do
                  Expect.equal (effectiveN (t, [ c; c ]) two) refused (sprintf "values of type %A" t)
                  Expect.equal (effectiveN two (t, [ c; c ])) refused (sprintf "weights of type %A" t)

              for w in [ -1.0; nan; infinity ] do
                  let weights = FloatType, [ Float w; Float 1.0 ]
                  Expect.equal (effectiveN two weights) refused (sprintf "a weight of %f" w)

                  Expect.equal
                      (effectiveN (FloatType, [ Null; Float 1.0 ]) weights)
                      refused
                      (sprintf "a weight of %f beside a null value" w)

              Expect.equal
                  (answer [ GroupBy([], [ { effectiveNOf with Weight = None } ]) ] (floatTable [ 1.0 ]) "r")
                  refused
                  "no weight column named"

          testCase
              "the weighted aggregates refuse a decimal value or weight past the float range, and the remedies answer"
          <| fun () ->
              let decimals cs = DecimalType, cs |> List.map Decimal
              let floats xs = FloatType, xs |> List.map Float
              let past = "1" + String('0', 400)
              let inside = "1" + String('0', 100)
              let factor = Lit(Decimal("0." + String('0', 399) + "1"))

              let after steps fn (xt, xs) (wt, ws) =
                  answer (steps @ [ GroupBy([], [ weightedAgg fn ]) ]) (tableOf [ "x", xt, xs; "w", wt, ws ]) "r"
                  |> Result.map List.head

              let scaled c =
                  after [ Derive(c, Binary(Mul, Col c, factor)) ]

              for fn, valuesScaled, weightsScaled in
                  [ AggFn.WeightedSum, 4.0, 4.0
                    AggFn.WeightedMean, 2.0, 2.0
                    AggFn.WeightedVariance, 1.0, 1.0 ] do
                  let ones = floats [ 1.0; 1.0 ]
                  let what = sprintf "%A: %s" fn
                  let overflows = Error "OverflowError"
                  Expect.isOk (after [] fn (decimals [ inside; "1" ]) ones) (what "a decimal value in range")
                  Expect.isOk (after [] fn ones (decimals [ inside; "1" ])) (what "a decimal weight in range")
                  Expect.equal (after [] fn (decimals [ past; "1" ]) ones) overflows (what "a value of 401 digits")
                  Expect.equal (after [] fn ones (decimals [ past; "1" ])) overflows (what "a weight of 401 digits")

                  // The remedies the cards give: one factor over the values, or over the weights.
                  Expect.equal
                      (scaled "x" fn (decimals [ past; "3" + String('0', 400) ]) ones)
                      (Ok(Float valuesScaled))
                      (what "values of 401 digits, scaled")

                  Expect.equal
                      (scaled "w" fn (floats [ 1.0; 3.0 ]) (decimals [ past; past ]))
                      (Ok(Float weightsScaled))
                      (what "weights of 401 digits, scaled")

                  for cast in [ "x"; "w" ] do
                      let column c =
                          if c = cast then decimals [ past; "1" ] else ones

                      Expect.equal
                          (after [ Derive(cast, Cast(FloatType, Col cast)) ] fn (column "x") (column "w"))
                          (Error "TypeError")
                          (what (sprintf "the cast of %s to float is refused" cast))

              // The factor the mean and the variance do not depend on, where only an intermediate leaves the range.
              for fn, w in [ AggFn.WeightedMean, 1e300; AggFn.WeightedVariance, 1e290 ] do
                  let xs = floats [ -1e10; 1e10 ]

                  let xs =
                      if fn = AggFn.WeightedMean then
                          floats [ 1e10; 1e10 ]
                      else
                          xs

                  let ws = floats [ w; w ]
                  let unit = after [] fn xs (floats [ 1.0; 1.0 ])
                  Expect.equal (after [] fn xs ws) (Error "OverflowError") (sprintf "%A under weights of %g" fn w)

                  Expect.equal
                      (after [ Derive("w", Binary(Mul, Col "w", Lit(Float(1.0 / w)))) ] fn xs ws)
                      unit
                      (sprintf "%A, its weights scaled" fn)

          testCase "every aggregate refuses decimal text that is not a decimal, of values or of weights"
          <| fun () ->
              let malformed = DecimalType, [ Decimal "abc"; Decimal "1" ]
              let two = FloatType, [ Float 1.0; Float 2.0 ]
              let refused = Error "AggError"

              for fn in
                  [ AggFn.WeightedSum
                    AggFn.WeightedMean
                    AggFn.WeightedVariance
                    AggFn.EffectiveN ] do
                  let over (xt, xs) (wt, ws) =
                      answer [ GroupBy([], [ weightedAgg fn ]) ] (tableOf [ "x", xt, xs; "w", wt, ws ]) "r"

                  Expect.equal (over malformed two) refused (sprintf "%A: a value" fn)
                  Expect.equal (over two malformed) refused (sprintf "%A: a weight" fn)

              for fn in
                  [ AggFn.Sum
                    AggFn.Mean
                    AggFn.Min
                    AggFn.Max
                    AggFn.Count
                    AggFn.Median
                    AggFn.StdDev
                    AggFn.First
                    AggFn.Last
                    AggFn.CountDistinct ] do
                  Expect.equal
                      (answer
                          [ GroupBy([], [ { weightedAgg fn with Weight = None } ]) ]
                          (tableOf [ "x", fst malformed, snd malformed ])
                          "r")
                      refused
                      (sprintf "%A" fn)

          testCase "the remedies for an overflow answer: a decimal scaled, an integer widened, a date truncated further"
          <| fun () ->
              let past = "1" + String('0', 400)

              let decimals =
                  tableOf [ "x", DecimalType, [ Decimal past; Decimal("3" + String('0', 400)) ] ]

              let after steps fn t =
                  answer (steps @ [ GroupBy([], [ { weightedAgg fn with Weight = None } ]) ]) t "r"
                  |> Result.map List.head

              let scale =
                  Derive("x", Binary(Mul, Col "x", Lit(Decimal("0." + String('0', 399) + "1"))))

              let cast ty = Derive("x", Cast(ty, Col "x"))

              for fn, expected in [ AggFn.Mean, 2.0; AggFn.Median, 2.0; AggFn.StdDev, 1.0 ] do
                  Expect.equal (after [] fn decimals) (Error "OverflowError") (sprintf "%A of 401 digits" fn)
                  Expect.equal (after [ cast FloatType ] fn decimals) (Error "TypeError") (sprintf "%A, cast" fn)
                  Expect.equal (after [ scale ] fn decimals) (Ok(Float expected)) (sprintf "%A, scaled" fn)

              Expect.equal
                  (after [ cast Int64Type ] AggFn.Sum (tableOf [ "x", IntType, [ Int Int32.MaxValue; Int 1 ] ]))
                  (Ok(Int64 2147483648L))
                  "an int32 sum, cast to int64"

              Expect.equal
                  (after [ cast DecimalType ] AggFn.Sum (tableOf [ "x", Int64Type, [ Int64 Int64.MaxValue; Int64 1L ] ]))
                  (Ok(Decimal "9223372036854775808"))
                  "an int64 sum, cast to decimal"

              Expect.equal
                  (after
                      [ Derive("x", Binary(Mul, Col "x", Lit(Float 0.25))) ]
                      AggFn.Sum
                      (floatTable [ 1.7e308; 1.7e308; -1.7e308 ]))
                  (Ok(Float(1.7e308 * 0.25)))
                  "a float sum, scaled"

              for day in [ "0000-01-01"; "0000-01-02" ] do
                  let trunc unit =
                      scalarOf ScalarFn.DateTrunc [ Str unit; Date day ]

                  Expect.equal (trunc "week") (Error "OverflowError") (sprintf "the week of %s" day)

                  for unit in [ "month"; "quarter"; "year" ] do
                      Expect.equal (trunc unit) (Ok(Date "0000-01-01")) (sprintf "the %s of %s" unit day)

              Expect.equal
                  (scalarOf ScalarFn.DateTrunc [ Str "week"; Date "0000-01-03" ])
                  (Ok(Date "0000-01-03"))
                  "the first Monday"

          testCase "the weighted mean and variance are refused where an intermediate leaves the range"
          <| fun () ->
              Expect.equal
                  (aggOf AggFn.WeightedMean (Some [ 1e300; 1e300 ]) [ 1e7; 1e7 ])
                  (Ok(Float 1e7))
                  "products of 1e307"

              Expect.equal
                  (aggOf AggFn.WeightedMean (Some [ 1e300; 1e300 ]) [ 1e10; 1e10 ])
                  (Error "OverflowError")
                  "of 1e310"

              Expect.equal
                  (aggOf AggFn.WeightedVariance (Some [ 1e290; 1e290 ]) [ -1e8; 1e8 ])
                  (Ok(Float 1e16))
                  "deviations of 1e8 under weights of 1e290"

              Expect.equal
                  (aggOf AggFn.WeightedVariance (Some [ 1e290; 1e290 ]) [ -1e10; 1e10 ])
                  (Error "OverflowError")
                  "deviations of 1e10, though the variance is 1e20"

          testCase "stddev keeps a small deviation's bits, and rounds only an answer below the least float"
          <| fun () ->
              let sd s =
                  aggOf AggFn.StdDev None [ s; 3.0 * s ] |> Result.map asFloat

              for s in [ 1e-150; 2e-154; 1e-160; 1.6e-162; 1.5e-162; 1e-200; 1e-300; 5e-324 ] do
                  match sd s with
                  | Ok v ->
                      Expect.isLessThanOrEqual
                          (abs (v - s))
                          (4.0 * Double.Epsilon + 4.0 * 2.2e-16 * s)
                          (sprintf "%g and three times it answer %g within four units in the last place" s s)
                  | Error e -> failtestf "%g and three times it are refused %s" s e

              Expect.equal (aggOf AggFn.StdDev None [ 1e-200; 1e-200 ]) (Ok(Float 0.0)) "equal values answer zero"

              Expect.equal
                  (aggOf AggFn.StdDev None [ 5e-324; 0.0 ])
                  (Ok(Float 0.0))
                  "an answer of half the least float rounds to zero"

              Expect.equal
                  (aggOf AggFn.StdDev None [ 1.7e308; -1.7e308 ])
                  (Ok(Float 1.7e308))
                  "deviations past the range answer"

          testCase "the negative binomial answers or is refused by name at any count, and not steadily in the counts"
          <| fun () ->
              let fitWith (theta: float option) (scale: float) =
                  let t =
                      tableOf
                          [ "x", FloatType, [ for k in 1..8 -> Float(float k) ]
                            "y",
                            FloatType,
                            [ 2.0; 3.0; 5.0; 4.0; 7.0; 8.0; 8.0; 11.0 ]
                            |> List.map (fun v -> Float(v * scale)) ]

                  match DataFrame.evalPipeline [ Fit(fitSpec (FitFamily.NegativeBinomial theta) FitLink.Log) ] t with
                  | Ok _ -> "ok"
                  | Error e -> caseName e

              let fitAt = fitWith None

              Expect.equal (fitAt 1e3) "ok" "counts near 1e3"
              Expect.equal (fitAt 1e6) "ok" "counts near 1e6"
              Expect.equal (fitAt 1e9) "FitError" "counts near 1e9: the deviance is below its rounding"
              Expect.equal (fitAt 1e20) "FitError" "counts past 2^53"
              Expect.equal (fitAt 1e300) "OverflowError" "counts near 1e300"
              // With theta fixed the not-converged refusal comes sooner, at a small theta first, and not steadily.
              Expect.equal (fitWith (Some 2.0) 3e6) "ok" "theta 2, counts near 3e6"
              Expect.equal (fitWith (Some 2.0) 1e7) "FitError" "theta 2, counts near 1e7"
              Expect.equal (fitWith (Some 50.0) 1e7) "ok" "theta 50, counts near 1e7"
              Expect.equal (fitWith (Some 2.0) 3e7) "ok" "theta 2, counts near 3e7: a larger count answers"

          testCase
              "the float window totals answer infinity past the range, a cumulative one stays there, and a rolling mean answers its mean"
          <| fun () ->
              let inf = Double.PositiveInfinity
              let big = 1.7e308

              Expect.equal
                  (windowOf WindowFn.CumulSum (floatTable [ big; big; -big ]))
                  (Ok [ Float big; Float inf; Float inf ])
                  "cumul"

              Expect.equal
                  (windowOf WindowFn.CumulSum (floatTable [ big; -big; big ]))
                  (Ok [ Float big; Float 0.0; Float big ])
                  "in range"

              Expect.equal
                  (windowOf WindowFn.RollingSum (floatTable [ big; big; -big; 1.0 ]))
                  (Ok [ Float big; Float inf; Float inf; Float 1.0 ])
                  "a rolling total leaves the range, and a later window comes back"

              // Past the range the mean is the one the formula answers a sixteenth of the way down, scaled back:
              // the same roundings, so 1.7e308 three times is 1.7e308 to the last bit the formula keeps.
              let sixteenth xs =
                  windowOf WindowFn.RollingMean (floatTable (xs |> List.map (fun x -> x / 16.0)))
                  |> Result.map (List.map (fun c -> Float(asFloat c * 16.0)))

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ big; big; big ]))
                  (sixteenth [ big; big; big ])
                  "a rolling mean of 1.7e308 three times"

              for c in
                  windowOf WindowFn.RollingMean (floatTable [ big; big; big ])
                  |> Result.defaultValue [] do
                  Expect.isLessThanOrEqual (abs (asFloat c - big)) (big * 2.3e-16) "within one ulp of 1.7e308"

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ big; big; -big ]))
                  (Ok [ Float big; Float big; Float(big / 3.0) ])
                  "a total that leaves the range and comes back"

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ -big; -big; -big ]))
                  (sixteenth [ -big; -big; -big ])
                  "below the range"

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ big; inf; 1.0 ]))
                  (Ok [ Float big; Float inf; Float inf ])
                  "a window holding infinity answers infinity, as before"

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ 5e307; 5e307; 5e307 ]))
                  (Ok [ Float 5e307; Float 5e307; Float 5e307 ])
                  "of 5e307 three times"

              Expect.equal
                  (windowOf WindowFn.RollingSum (floatTable [ 1e16; 1.0; 1.0; 1.0; 1.0 ]))
                  (Ok [ Float 1e16; Float 1e16; Float 1e16; Float 3.0; Float 3.0 ])
                  "each window is summed afresh"

          testCase
              "rolling-mean answers the bits it answered wherever its window's total is in range, and the mean where it is not"
          <| fun () ->
              let rng = Random 6232

              let magnitudes =
                  [| 1.0; 1e3; 1e-3; 1e100; 1e-300; 1e307; 8e307; 1.7e308; Double.MaxValue |]

              let xs =
                  [ for _ in 1..30000 ->
                        let m = magnitudes[rng.Next magnitudes.Length]
                        (rng.NextDouble() - 0.5) * 2.0 * m ]

              let means =
                  match windowOf WindowFn.RollingMean (floatTable xs) with
                  | Ok cs -> cs |> List.map asFloat |> Array.ofList
                  | Error e -> failwith e

              let xs = Array.ofList xs
              let mutable scaled = 0

              for i in 0 .. xs.Length - 1 do
                  let window = xs[max 0 (i - 2) .. i]
                  let total = Array.fold (+) 0.0 window
                  let n = float window.Length

                  if Double.IsFinite total then
                      Expect.equal
                          (BitConverter.DoubleToInt64Bits means[i])
                          (BitConverter.DoubleToInt64Bits(total / n))
                          (sprintf "row %d: the bits of total / count" i)
                  else
                      scaled <- scaled + 1
                      let quarter = window |> Array.fold (fun acc x -> acc + x * 0.25) 0.0

                      Expect.equal
                          means[i]
                          (quarter / n * 4.0)
                          (sprintf "row %d: the mean of a window past the range" i)

                      Expect.isTrue (Double.IsFinite means[i]) (sprintf "row %d: finite" i)

              Expect.isGreaterThan scaled 100 "the pool reaches windows past the range"

          testCase "an int64 window total is refused past the range"
          <| fun () ->
              let longs xs =
                  tableOf [ "x", Int64Type, xs |> List.map Int64 ]

              Expect.equal
                  (windowOf WindowFn.CumulSum (longs [ Int64.MaxValue; 1L ]))
                  (Error "OverflowError")
                  "cumul past the range"

              Expect.equal
                  (windowOf WindowFn.CumulSum (longs [ Int64.MaxValue; 0L ]))
                  (Ok [ Int64 Int64.MaxValue; Int64 Int64.MaxValue ])
                  "cumul at the range"

              Expect.equal
                  (windowOf WindowFn.RollingSum (longs [ Int64.MaxValue; 1L ]))
                  (Error "OverflowError")
                  "rolling past"

          testCase
              "kmeans answers at any scale as it does at a common power of two of it, and states withinSS past the range as infinity"
          <| fun () ->
              let km (standardise: bool) (output: KMeansOutput) (column: string) (xs: float list) =
                  answer
                      [ KMeans
                            { kmeansSpec with
                                Features = [ "a", Col "x" ]
                                Standardise = standardise
                                Output = output } ]
                      (floatTable xs)
                      column

              let twoTo (k: int) = Math.Pow(2.0, float k)
              let scaled k xs = xs |> List.map (fun x -> x * twoTo k)

              let same standardise (xs: float list) k what =
                  let got = km standardise KMeansOutput.Assignments "cluster" xs
                  Expect.isOk got (what + " answers")
                  Expect.equal got (km standardise KMeansOutput.Assignments "cluster" (scaled k xs)) what

              // Standardised: the total past the range, a deviation past it, the squares past it, and the
              // squares below it.
              same true [ 9e307; 9e307; 1.0; 2.0 ] -1000 "9e307, 9e307, 1, 2 standardised"
              same true [ 1.7e308; -1.7e308; 1.7e308; 1.0 ] -1000 "a deviation past the range"
              same true [ 1e200; 1e200; 1.0; 2.0 ] -600 "squared deviations past the range"
              same true [ 1e-200; 1e-200; 3e-200; 4e-200 ] 600 "squared deviations below the range"
              same true [ 8e307; 8e307; 1.0; 2.0 ] -1000 "in range, as before"

              Expect.notEqual
                  (km true KMeansOutput.Assignments "cluster" [ 1e200; 1e200; 1.0; 2.0 ])
                  (km true KMeansOutput.Assignments "cluster" [ 3.0; 3.0; 3.0; 3.0 ])
                  "a feature whose squares leave the range is no longer read as zero"

              // Unstandardised: every squared distance past the range, and every one below it.
              let big = [ 1e300; 2e300; 3e300; 4e300 ]
              same false big -1000 "1e300 to 4e300"

              Expect.equal
                  (km false KMeansOutput.Assignments "cluster" big)
                  (Ok [ Int 2; Int 2; Int 1; Int 1 ])
                  "1e300 to 4e300 clusters in pairs"

              same false [ 1e-300; 2e-300; 3e-300; 4e-300 ] 1000 "1e-300 to 4e-300"

              Expect.isOk
                  (km false KMeansOutput.Assignments "cluster" [ 5e-324; 1e-323; 1.0; Double.MaxValue ])
                  "subnormal to the largest"

              // A centre is the scaled run's centre, scaled back exactly.
              let centresOf xs = km false KMeansOutput.Centres "a" xs

              match centresOf big, centresOf (scaled -1000 big) with
              | Ok cs, Ok small ->
                  Expect.equal
                      cs
                      (small |> List.map (fun c -> Float(asFloat c * twoTo 1000)))
                      "centres scale back exactly"
              | a, b -> failtestf "kmeans centres did not answer: %A %A" a b

              // withinSS truly past the range is infinity; the assignment is still the scaled run's.
              let far = [ 0.0; 2e154; 1e300; 1e300 ]

              Expect.equal
                  (km false KMeansOutput.Summary "withinSS" far)
                  (Ok [ Float Double.PositiveInfinity ])
                  "withinSS past the range"

              Expect.equal
                  (km false KMeansOutput.Assignments "cluster" far)
                  (km false KMeansOutput.Assignments "cluster" (scaled -1000 far))
                  "its assignment"

              let d = 1e154 * twoTo -600

              Expect.equal
                  (km false KMeansOutput.Summary "withinSS" (scaled -600 far))
                  (Ok [ Float(d * d + d * d) ])
                  "in range at a scale"

          testCase "over a column that is not a number, cumul-sum answers zero and the rolling functions null"
          <| fun () ->
              let strings = tableOf [ "x", StringType, [ Str "a"; Str "b" ] ]
              Expect.equal (windowOf WindowFn.CumulSum strings) (Ok [ Float 0.0; Float 0.0 ]) "cumul-sum"
              Expect.equal (windowOf WindowFn.RollingSum strings) (Ok [ Null; Null ]) "rolling-sum"
              Expect.equal (windowOf WindowFn.RollingMean strings) (Ok [ Null; Null ]) "rolling-mean"
              let ints = tableOf [ "x", IntType, [ Int 1; Int 2 ] ]

              Expect.equal
                  (windowOf WindowFn.CumulSum ints)
                  (Ok [ Float 1.0; Float 3.0 ])
                  "an int32 column answers floatTable"

              Expect.equal (windowOf WindowFn.RollingSum ints) (Ok [ Float 1.0; Float 3.0 ]) "rolling over int32" ]

[<Tests>]
let tests =
    testList "Pipeline method cards, from the evaluator's side (Phase 623)" [ refusalTests; typingTests; limitTests ]
