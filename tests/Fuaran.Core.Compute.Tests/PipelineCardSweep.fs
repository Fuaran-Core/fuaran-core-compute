module Fuaran.Compute.Tests.PipelineCardSweep

// ---------------------------------------------------------------------------
// Phase 623 (D623.1): the cards' refusals, read from the evaluator's side.
//
// PipelineCardTests checks that each refusal a card names can occur. This file checks the other
// direction: it drives every member over a wide pool (a value of every column type, the extremes of
// each, every expression class that can refuse, unbound and wrongly bound slots, two units, sources
// that cannot be resolved) and fails on any refusal a card does not name, and on any exception not on
// a short allow-list (two entries, D623.1's findings: `abs` of the least int32, and kmeans
// standardising a feature whose running total leaves the float range). Each probe is charged
// to the cards whose member it exercises:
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
      Input: Table
      Tags: string list }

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

/// Whether a probe applies `abs` to the least int32: the one exception on the allow-list.
let private absOfLeast (f: ScalarFn) (args: Cell list) =
    f = ScalarFn.Abs && List.contains (Int Int32.MinValue) args

let private leastTag = "abs-least-int32"

/// The second exception the evaluator raises: kmeans standardising a feature whose running total
/// leaves the float range (D623.1's finding).
let private standardiseTag = "kmeans-standardised-total-past-range"

// ── the scalar functions ───────────────────────────────────────────────────────────────────────────

let private scalarProbes () : Probe seq =
    let probe (f: ScalarFn) (args: Cell list) =
        { Cards = [ scalarId f; step "derive" ]
          What = sprintf "%A over %A" f args
          Steps = [ Derive("z", ApplyFn(f, args |> List.map Lit)) ]
          Input = oneRow
          Tags = if absOfLeast f args then [ leastTag ] else [] }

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
                          Input = united
                          Tags = if f = ScalarFn.Abs then [ leastTag ] else [] }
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

/// Every expression class that can refuse, each with whether it applies `abs` to the least int32.
let private refusingExprs: (string * ColExpr * bool) list =
    [ "an int32 total past the range", Binary(Add, Lit(Int Int32.MaxValue), Lit(Int 1)), false
      "an int64 product past the range", Binary(Mul, Lit(Int64 Int64.MaxValue), Lit(Int64 2L)), false
      "a string added to a number", Binary(Add, Col "s", Lit(Int 1)), false
      "a division by zero", Binary(Div, Col "o", Lit(Int 0)), false
      "a remainder by zero", Binary(Mod, Col "o", Lit(Int 0)), false
      "a decimal divided by zero", Binary(Div, Col "m", Lit(Decimal "0")), false
      "a function with no argument", ApplyFn(Abs, []), false
      "a function of a string", ApplyFn(Sqrt, [ Col "s" ]), false
      "the clock's day", Now NowGrain.Date, false
      "the clock's instant", Now NowGrain.Timestamp, false
      "an unbound parameter", Param "nope", false
      "a parameter bound to a string, added", Binary(Add, Param "pStr", Lit(Int 1)), false
      "a call to no definition", Call("nope", []), false
      "an argument outside a definition", Arg "q", false
      "an unbound list", InParam(Col "x", "nope"), false
      "a list bound to a number", InParam(Col "x", "pInt"), false
      "one knot", Interpolate(Col "x", [ 1.0, 1.0 ], InterpKind.Linear, InterpOutside.Clamp), false
      "knots out of order", Interpolate(Col "x", [ 2.0, 1.0; 1.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp), false
      "a knot that is not finite",
      Interpolate(Col "x", [ 1.0, nan; 2.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp),
      false
      "an unbound curve", InterpolateParam(Col "x", "nope", InterpKind.Linear, InterpOutside.Clamp), false
      "a curve bound to a number", InterpolateParam(Col "x", "pInt", InterpKind.Linear, InterpOutside.Clamp), false
      "a curve over a string",
      Interpolate(Col "s", [ 1.0, 1.0; 2.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp),
      false
      "a cast of an unreadable string", Cast(IntType, Lit(Str "xx")), false
      "a cast past the int32 range", Cast(IntType, Lit(Float 1e300)), false
      "a cast of a decimal past the float range", Cast(FloatType, Lit(Decimal("1" + String('0', 400)))), false
      "an unbound rounding scale", Rounded(Col "x", rounding (Slot.Param "nope")), false
      "a rounding scale bound to a string", Rounded(Col "x", rounding (Slot.Param "pStr")), false
      "a huge rounding scale", Rounded(Col "x", rounding (Slot.Lit 1000000)), false
      "a negative rounding scale", Rounded(Col "m", rounding (Slot.Lit -5)), false
      "a quotient by zero", Quotient(Col "m", Lit(Decimal "0"), rounding (Slot.Lit 2)), false
      "a quotient of strings", Quotient(Col "s", Col "s", rounding (Slot.Lit 2)), false
      "two units added", Binary(Add, Col "len", Col "dur"), false
      "a conversion across dimensions", Convert(Col "len", unitOf "s"), false
      "a conversion of a column with no unit", Convert(Col "x", unitOf "m"), false
      "abs of the least int32", ApplyFn(Abs, [ Lit(Int Int32.MinValue) ]), true
      "abs of the least int64", ApplyFn(Abs, [ Lit(Int64 Int64.MinValue) ]), false
      "pow past the int32 range", ApplyFn(Pow, [ Lit(Int 2); Lit(Int 31) ]), false
      "the week before the first day", ApplyFn(DateTrunc, [ Lit(Str "week"); Lit(Date "0000-01-01") ]), false
      "not of a number", Not(Lit(Int 1)), false
      "coalesce of two types", Coalesce [ Lit(Int 1); Lit(Str "a") ], false
      "a case of two types", Case([ Lit(Bool true), Lit(Int 1) ], Lit(Str "a")), false
      "a list of another type", InList(Col "x", [ Lit(Str "a") ]), false
      "a contains over numbers", Binary(Contains, Col "x", Lit(Int 1)), false ]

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
        for what, e, least in refusingExprs do
            let tags = if least then [ leastTag ] else []

            let probe cards steps =
                { Cards = cards
                  What = what
                  Steps = steps
                  Input = exprTable
                  Tags = tags }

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
          Input = exprTable
          Tags = [] }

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
          Input = exprTable
          Tags = [] }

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
/// read (ordinary, negative, huge, tiny, not finite, of another type, all zero, all null), a group,
/// a pivot key and an order.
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
                          Input = aggTable
                          Tags = [] }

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
              Input = aggTable
              Tags = [] }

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
                              Input = aggTable
                              Tags = [] }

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
              Input = aggTable
              Tags = [] }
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
                    // An estimated theta adds one term per unit of each count, every iteration: responses
                    // near the float range never answer (D623.1's finding), so the sweep does not ask.
                    if not (family = FitFamily.NegativeBinomial None && response = "huge") then
                        yield
                            { Cards = [ step "fit"; familyId family; linkId link ]
                              What = sprintf "fit %A under %A of %s" family link response
                              Steps =
                                [ Fit
                                      { fitSpec family link with
                                          Response = response } ]
                              Input = fitTable
                              Tags = [] }

        // What the fit and predict steps refuse of their own.
        let own card what steps =
            { Cards = [ step card ]
              What = what
              Steps = steps
              Input = exprTable
              Tags = [] }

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
          Input = input
          Tags = [] }

    seq {
        for c in valueColumns do
            yield
                probe
                    (sprintf "kmeans over %s" c)
                    { kmeansSpec with
                        Features = [ "a", Col c ] }
                    aggTable

            yield
                { probe
                      (sprintf "kmeans over %s, standardised" c)
                      { kmeansSpec with
                          Features = [ "a", Col c ]
                          Standardise = true }
                      aggTable with
                    Tags = if c = "f" then [ standardiseTag ] else [] }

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
          Input = exprTable
          Tags = [] }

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

let private probes () : Probe list =
    [ yield! scalarProbes ()
      yield! expressionProbes ()
      yield! defineProbes ()
      yield! slotProbes ()
      yield! aggregateProbes ()
      yield! windowProbes ()
      yield! fitProbes ()
      yield! kmeansProbes ()
      yield! tableProbes () ]

/// How long the whole sweep may take: a probe still running then never answers, which is a finding.
let private bound = TimeSpan.FromMinutes 2.0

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

/// The exceptions the evaluator may raise instead of refusing, each admitted only on a probe carrying
/// its tag.
let private allowList: (string * Type) list =
    [ leastTag, typeof<OverflowException>
      standardiseTag, typeof<IndexOutOfRangeException> ]

let private refusalsOf (id: string) : Set<string> =
    match PipelineCards.card id with
    | Some c -> c.Signature.Refusals |> List.map _.Name |> set
    | None -> Set.empty

/// Each card's refusals the sweep reached, and each (card, refusal) the evaluator answered that the
/// card does not name, with the first probe that answered it. `UnknownColumn` is the format's own
/// refusal, answered before a call; no card names it.
let private sweep (named: string -> Set<string>) (allowed: (string * Type) list) =
    let reached = Dictionary<string, HashSet<string>>()
    let unnamed = Dictionary<string * string, string>()

    let reach card name =
        match reached.TryGetValue card with
        | true, s -> s.Add name |> ignore
        | false, _ -> reached[card] <- HashSet [ name ]

    for p, outcome in outcomes.Value do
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
            let admitted =
                allowed
                |> List.exists (fun (tag, t) -> List.contains tag p.Tags && t.IsInstanceOfType e)

            if not admitted then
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

/// Each card the sweep does not reach, and each refusal a card names that the sweep never answers.
let private unreached (named: string -> Set<string>) =
    let reachedOf, _ = sweep named allowList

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
        [ testCase "over the sweep, every refusal is named and no exception is raised but the allowed one"
          <| fun () ->
              let _, unnamed = sweep refusalsOf allowList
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

              let _, unnamed =
                  sweep (without "compute.transform.derive" "UnpinnedClock") allowList

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.transform.derive answers UnpinnedClock")
                  "derive's clock refusal, left out, is found"

              let _, unnamed = sweep (without "compute.scalar-fn.abs" "OverflowError") allowList

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.scalar-fn.abs answers OverflowError")
                  "abs's overflow, left out, is found"

          testCase "the sweep goes red on an exception off the allow-list"
          <| fun () ->
              let _, unnamed = sweep refusalsOf []

              Expect.exists
                  unnamed
                  (fun s -> s.StartsWith "compute.scalar-fn.abs answers throws OverflowException")
                  "abs of the least int32 throws, and with no allow-list that is found"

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
        [ testCase "round answers the nearest whole number for every float but the two kinds its card names"
          <| fun () ->
              let half = 0.49999999999999994
              let p52 = 4503599627370496.0

              let edges =
                  [ half
                    -half
                    0.5
                    -0.5
                    BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits half - 1L)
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
                    2.5
                    -2.5
                    1e300 ]

              let rng = Random 623

              let sample =
                  [ for _ in 1..20000 ->
                        let scale = Math.Pow(2.0, float (rng.Next(-4, 60)))
                        (rng.NextDouble() - 0.5) * 2.0 * scale ]
                  @ [ for _ in 1..2000 -> p52 + float (rng.Next(0, 1 <<< 30)) ]

              let xs = edges @ sample

              let rounded =
                  match answer [ Derive("z", ApplyFn(ScalarFn.Round, [ Col "x" ])) ] (floatTable xs) "z" with
                  | Ok cs -> cs |> List.map asFloat
                  | Error e -> failwith e

              let named (x: float) =
                  abs x = half
                  || (abs x > p52 && abs x < 2.0 * p52 && Math.Floor x = x && abs (x % 2.0) = 1.0)

              for x, r in List.zip xs rounded do
                  let nearest = Math.Round(x, MidpointRounding.AwayFromZero)

                  if named x then
                      Expect.equal
                          r
                          (nearest + float (sign x))
                          (sprintf "round %.17g is one away from zero, as the card names" x)
                  else
                      Expect.equal r nearest (sprintf "round %.17g is the nearest whole number" x)

              Expect.equal (scalarOf ScalarFn.Round [ Float half ]) (Ok(Float 1.0)) "0.49999999999999994 answers 1"
              Expect.equal (scalarOf ScalarFn.Round [ Float -half ]) (Ok(Float -1.0)) "its negative answers -1"

              Expect.equal
                  (scalarOf ScalarFn.Round [ Float(p52 + 1.0) ])
                  (Ok(Float(p52 + 2.0)))
                  "2^52 + 1 answers 2^52 + 2"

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

          testCase "abs of the least int64 is refused, of the next answered"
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

              Expect.throwsT<OverflowException>
                  (fun () -> scalarOf ScalarFn.Abs [ Int Int32.MinValue ] |> ignore)
                  "the least int32 raises"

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

          testCase "effective-n is refused past both ends of the weights' range"
          <| fun () ->
              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 6e153; 6e153 ]) [ 1.0; 2.0 ])
                  (Ok(Float 2.0))
                  "a total weight of 1.2e154"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1e154; 1e154 ]) [ 1.0; 2.0 ])
                  (Error "OverflowError")
                  "a total of 2e154"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1e200; 1e200 ]) [ 1.0; 2.0 ])
                  (Error "OverflowError")
                  "weights of 1e200"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1.6e-162; 1.6e-162 ]) [ 1.0; 2.0 ])
                  (Ok(Float 1.0))
                  "weights of 1.6e-162 answer, and lose precision: 1, not 2"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1e-150; 1e-150 ]) [ 1.0; 2.0 ])
                  (Ok(Float 2.0))
                  "weights of 1e-150"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1.57e-162; 1.57e-162 ]) [ 1.0; 2.0 ])
                  (Error "OverflowError")
                  "1.57e-162"

              Expect.equal
                  (aggOf AggFn.EffectiveN (Some [ 1e-200; 1e-200 ]) [ 1.0; 2.0 ])
                  (Error "OverflowError")
                  "weights of 1e-200"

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

          testCase "stddev loses a deviation's square below 2^-511, and answers zero at or below about 1.57e-162"
          <| fun () ->
              let sd s =
                  aggOf AggFn.StdDev None [ s; 3.0 * s ] |> Result.map asFloat

              let near (x: float) s =
                  match sd s with
                  | Ok v -> abs (v - x) <= 1e-12 * abs x
                  | Error _ -> false

              Expect.isTrue (near 1e-150 1e-150) "1e-150 and 3e-150 answer 1e-150"
              Expect.isTrue (near 2e-154 2e-154) "2e-154 and 6e-154 answer 2e-154"
              Expect.isFalse (near 1e-160 1e-160) "1e-160 and 3e-160 lose precision"
              Expect.notEqual (sd 1.6e-162) (Ok 0.0) "1.6e-162 is not yet zero"
              Expect.equal (sd 1.5e-162) (Ok 0.0) "1.5e-162 is zero"
              Expect.equal (sd 1e-200) (Ok 0.0) "1e-200 and 3e-200 answer 0"

          testCase "the float window totals answer infinity past the range, and a cumulative one stays there"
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

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ big; big; big ]))
                  (Ok [ Float big; Float inf; Float inf ])
                  "a rolling mean of 1.7e308 three times"

              Expect.equal
                  (windowOf WindowFn.RollingMean (floatTable [ 5e307; 5e307; 5e307 ]))
                  (Ok [ Float 5e307; Float 5e307; Float 5e307 ])
                  "of 5e307 three times"

              Expect.equal
                  (windowOf WindowFn.RollingSum (floatTable [ 1e16; 1.0; 1.0; 1.0; 1.0 ]))
                  (Ok [ Float 1e16; Float 1e16; Float 1e16; Float 3.0; Float 3.0 ])
                  "each window is summed afresh"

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

          testCase "kmeans standardising raises past the float range, and zeroes a feature whose squares leave it"
          <| fun () ->
              let km xs =
                  answer
                      [ KMeans
                            { kmeansSpec with
                                Features = [ "a", Col "x" ]
                                Standardise = true
                                Output = KMeansOutput.Assignments } ]
                      (floatTable xs)
                      "cluster"

              Expect.isOk (km [ 8e307; 8e307; 1.0; 2.0 ]) "a total of 1.6e308 answers"

              Expect.throwsT<IndexOutOfRangeException>
                  (fun () -> km [ 9e307; 9e307; 1.0; 2.0 ] |> ignore)
                  "a total of 1.8e308 raises"

              Expect.throwsT<IndexOutOfRangeException>
                  (fun () -> km [ 1.7e308; -1.7e308; 1.7e308; 1.0 ] |> ignore)
                  "a deviation past the range raises, though the total is in range"

              // A constant feature standardises to zero in every row: a feature that clusters as it does
              // reads as zero throughout.
              let constant = km [ 3.0; 3.0; 3.0; 3.0 ]
              Expect.equal (km [ 1e200; 1e200; 1.0; 2.0 ]) constant "squares past the range: every value reads as zero"
              Expect.notEqual (km [ 1e100; 1e100; 1.0; 2.0 ]) constant "squares in range: the rows are told apart"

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
