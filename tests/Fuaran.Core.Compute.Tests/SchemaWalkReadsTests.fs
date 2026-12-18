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
let private sourcesNecessaryLaw = "every source sourcesOf lists, denied alone"

let private sourcesSufficientLaw =
    "with only the sources sourcesOf lists resolvable"

let private peerNecessaryLaw =
    "every column peerReadsOf lists of a table, dropped alone"

let private peerSufficientLaw =
    "a table carrying only the columns peerReadsOf lists of it"

let private namesRefusedLaw = "the table namesMustMatch names"
let private namesFreeLaw = "a table namesMustMatch does not name"

/// The laws the family fails over the answers `ports`.
let private failingOver (ports: SchemaWalkReadsConformance.StepReads) : string list =
    SchemaWalkReadsConformance.lawsWith ports 7390 252 |> failures

/// Does a law whose name starts with `law` fail over the answers `ports`?
let private redOver (law: string) (ports: SchemaWalkReadsConformance.StepReads) : bool =
    failingOver ports |> List.exists (fun name -> name.StartsWith law)

/// Does a law whose name starts with `law` fail over the port `reads` of the input?
let private redOn (law: string) (reads: Transform -> string list) : bool =
    redOver
        law
        { SchemaWalkReadsConformance.shipped with
            Input = reads }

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
      Bootstrap(
          BootstrapSpec.create
              [ { Name = "s"
                  Fn = Sum
                  Of = "a"
                  Weight = None } ]
              2
              1L
      ) ]

[<Tests>]
let schemaWalkReadsTests =
    testList
        "SchemaWalk.readsOf"
        [

          testCase "the step-reads laws hold at the reference run and at a second seed"
          <| fun _ ->
              Expect.isEmpty (failures (SchemaWalkReadsConformance.laws 7390 252)) "the reference run"
              Expect.isEmpty (failures (SchemaWalkReadsConformance.laws 11 252)) "a second seed"

          testCase "the guard reports a window function a short run never draws"
          <| fun _ ->
              let guard =
                  SchemaWalkReadsConformance.laws 7390 210
                  |> List.filter (fun r -> r.Kind = LawKind.Guard "step")

              Expect.hasLength guard 1 "one step guard"
              Expect.isFalse guard.Head.Passed "210 iterations reach ten rounds of the twelve window functions"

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
                  (SchemaWalk.readsOf (
                      GroupBy(
                          [ "g"; "a" ],
                          [ { Name = "n"
                              Fn = Count
                              Of = "a"
                              Weight = None } ]
                      )
                  ))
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

// Phase 743 — the tables a step reads besides its input (`Transform.sourcesOf`), what it requires of each
// (`SchemaWalk.peerReadsOf`) and the one whose names its input's must equal (`SchemaWalk.namesMustMatch`),
// certified by the same family against the evaluator's unresolved-source, unknown-column and `JoinError`
// refusals, and shown to go red against a port of each that differs from the evaluator; and the error's
// discriminator (`EvalError.kind`), pinned case by case.

/// The tables the hand-pinned readings resolve: the input under another name, and a right source keyed by `k`.
let private sources: Map<string, Table> =
    let col name ty cells =
        Vec.columnOfCells (Field.create name ty) cells

    Map.ofList
        [ "same", table
          "right",
          { Schema = [ Field.create "k" StringType; Field.create "r" IntType ]
            Columns = [ col "k" StringType [ Str "p"; Str "q" ]; col "r" IntType [ Int 1; Int 2 ] ] } ]

let private evalAmong (among: Map<string, Table>) (pipeline: Transform list) : Result<Table, EvalError> =
    let resolve name =
        match Map.tryFind name among with
        | Some t -> Ok t
        | None -> Error(EvalError.UnresolvedSource name)

    DataFrame.evalPipelineWith resolve pipeline table

[<Tests>]
let schemaWalkPeerReadsTests =
    testList
        "SchemaWalk.peerReadsOf"
        [

          testCase "the peer guard judges every verb that reads another table, and every form of a model"
          <| fun _ ->
              let guard =
                  SchemaWalkReadsConformance.laws 7390 252
                  |> List.filter (fun r -> r.Kind = LawKind.Guard "peer")

              Expect.hasLength guard 1 "one peer guard"
              Expect.isTrue guard.Head.Passed "the reference run reaches every one"
              let reached = guard.Head.Reached |> Map.ofList

              for key in
                  [ "join"
                    "union"
                    "intersect"
                    "except"
                    "predict"
                    "predict from training rows"
                    "predict from a coefficient table"
                    "source denied"
                    "other table's column dropped"
                    "names differed"
                    "unlisted columns renamed" ] do
                  Expect.isGreaterThan (defaultArg (Map.tryFind key reached) 0) 0 key

          // ---- go-red: Transform.sourcesOf ----

          testCase "a port that misses a prediction's model goes red: the evaluator resolves it"
          <| fun _ ->
              let port t =
                  match t with
                  | Predict _ -> []
                  | _ -> Transform.sourcesOf t

              Expect.isTrue
                  (redOver
                      sourcesSufficientLaw
                      { SchemaWalkReadsConformance.shipped with
                          Sources = port })
                  "the sufficient law finds the model resolved"

          testCase "a wildcard port that lists a table for every step goes red: most steps resolve none"
          <| fun _ ->
              let port t =
                  Ref "right" :: Transform.sourcesOf t |> List.distinct

              Expect.isTrue
                  (redOver
                      sourcesNecessaryLaw
                      { SchemaWalkReadsConformance.shipped with
                          Sources = port })
                  "the necessary law finds a listed table no step resolves"

          // ---- go-red: SchemaWalk.peerReadsOf ----

          testCase "a port that requires a join's left keys of its right source goes red"
          <| fun _ ->
              let port t =
                  match t with
                  | Join(source, on, _) -> [ source, on |> List.collect (fun (l, r) -> [ l; r ]) ]
                  | _ -> SchemaWalk.peerReadsOf t

              Expect.isTrue
                  (redOver
                      peerNecessaryLaw
                      { SchemaWalkReadsConformance.shipped with
                          Peers = port })
                  "the necessary law refutes a left key required of the right"

          testCase "a port that requires a set operation's peer's column by name goes red: it requires its names"
          <| fun _ ->
              let port t =
                  match t with
                  | Union source
                  | Intersect source
                  | Except source -> [ source, [ "a" ] ]
                  | _ -> SchemaWalk.peerReadsOf t

              Expect.isTrue
                  (redOver
                      peerNecessaryLaw
                      { SchemaWalkReadsConformance.shipped with
                          Peers = port })
                  "the necessary law: dropping the column is a JoinError, not an unknown column"

          testCase "a port that misses a coefficient table's term goes red"
          <| fun _ ->
              let port t =
                  match t with
                  | Predict({ Model = PredictModel.Coefficients source } as spec) ->
                      [ source, spec.Fit.GroupBy @ [ "estimate" ] ]
                  | _ -> SchemaWalk.peerReadsOf t

              Expect.isTrue
                  (redOver
                      peerSufficientLaw
                      { SchemaWalkReadsConformance.shipped with
                          Peers = port })
                  "the sufficient law finds the term read"

          testCase "a port that reads a prediction's training rows as its input goes red: they carry the response"
          <| fun _ ->
              let port t =
                  match t with
                  | Predict({ Model = PredictModel.Training source }) -> [ source, SchemaWalk.readsOf t ]
                  | _ -> SchemaWalk.peerReadsOf t

              Expect.isTrue
                  (redOver
                      peerSufficientLaw
                      { SchemaWalkReadsConformance.shipped with
                          Peers = port })
                  "the sufficient law finds the response read of the training rows"

          // ---- go-red: SchemaWalk.namesMustMatch ----

          testCase "a port that holds only a union to its peer's names goes red: intersect and except are held too"
          <| fun _ ->
              let port t =
                  match t with
                  | Union source -> Some source
                  | _ -> None

              Expect.isTrue
                  (redOver
                      namesFreeLaw
                      { SchemaWalkReadsConformance.shipped with
                          NamesMatch = port })
                  "the names law finds an intersect or an except refusing renamed names"

          testCase "a port that holds a join to its right source's names goes red"
          <| fun _ ->
              let port t =
                  match t with
                  | Join(source, _, _) -> Some source
                  | _ -> SchemaWalk.namesMustMatch t

              Expect.isTrue
                  (redOver
                      namesRefusedLaw
                      { SchemaWalkReadsConformance.shipped with
                          NamesMatch = port })
                  "the names law finds a join accepting a renamed right"

          // ---- the readings D743.1 rules on ----

          testCase "every step's peer reads and name requirement are over its sources, in their order"
          <| fun _ ->
              for step in everyVerb do
                  let verb = Transform.verbName step

                  Expect.equal (SchemaWalk.peerReadsOf step |> List.map fst) (Transform.sourcesOf step) verb

                  match SchemaWalk.namesMustMatch step with
                  | Some s -> Expect.contains (Transform.sourcesOf step) s verb
                  | None -> ()

              let reading =
                  everyVerb
                  |> List.filter (Transform.sourcesOf >> List.isEmpty >> not)
                  |> List.map Transform.verbName

              Expect.equal
                  reading
                  [ "join"; "union"; "intersect"; "except"; "predict" ]
                  "the verbs that read another table"

          testCase "a join requires its right keys of its right source, for every kind"
          <| fun _ ->
              for how in [ Inner; Left; Right; Outer; Semi; Anti ] do
                  let step = Join(Ref "right", [ "g", "k"; "a", "r"; "g", "k" ], how)
                  Expect.equal (SchemaWalk.peerReadsOf step) [ Ref "right", [ "k"; "r" ] ] (sprintf "%A" how)

                  match evalAmong sources [ Join(Ref "right", [ "g", "zz" ], how) ] with
                  | Error(EvalError.UnknownColumn("zz", _)) -> ()
                  | other -> failtestf "%A: an absent right key answered %A" how other

          testCase "a set operation requires its peer's names, in order, and no column of it by name"
          <| fun _ ->
              let reversed: Table =
                  { Schema = List.rev table.Schema
                    Columns = List.rev table.Columns }

              for make in [ Union; Intersect; Except ] do
                  let step = make (Ref "same")
                  let verb = Transform.verbName step
                  Expect.equal (SchemaWalk.peerReadsOf step) [ Ref "same", [] ] verb
                  Expect.equal (SchemaWalk.namesMustMatch step) (Some(Ref "same")) verb
                  Expect.isOk (evalAmong sources [ step ]) (verb + " over its own names")

                  match evalAmong (Map.add "same" reversed sources) [ step ] with
                  | Error(EvalError.JoinError _) -> ()
                  | other -> failtestf "%s over the names reversed answered %A" verb other

          testCase "a prediction requires of its model what the evaluator reads of it"
          <| fun _ ->
              let fit =
                  { FitSpec.ols "y" [ "x", Col "x"; "xa", Binary(Mul, Col "x", Col "a") ] with
                      GroupBy = [ "g" ]
                      Weights = Some "w"
                      Offset = Some(Col "o") }

              let training = Predict(PredictSpec.ofTraining fit (Ref "m"))

              Expect.equal
                  (SchemaWalk.peerReadsOf training)
                  [ Ref "m", [ "y"; "g"; "w"; "x"; "a"; "o" ] ]
                  "the training rows: what a fit of the spec reads"

              let coefficients =
                  Predict
                      { PredictSpec.ofTraining fit (Ref "m") with
                          Model = PredictModel.Coefficients(Ref "c") }

              Expect.equal (Transform.sourcesOf coefficients) [ Ref "c" ] "the coefficient table is the source"

              Expect.equal
                  (SchemaWalk.peerReadsOf coefficients)
                  [ Ref "c", [ "g"; "term"; "estimate" ] ]
                  "a coefficient table: the group keys, term and estimate"

              Expect.isNone (SchemaWalk.namesMustMatch coefficients) "no name requirement" ]

/// One error of every case, beside the kind it is pinned to.
let private everyError: (EvalError * string) list =
    [ EvalError.UnknownColumn("secret", [ "a" ]), "UnknownColumn"
      EvalError.TypeError "secret", "TypeError"
      EvalError.AggError "secret", "AggError"
      EvalError.JoinError "secret", "JoinError"
      EvalError.ArityError("secret", 1, 2), "ArityError"
      EvalError.UnresolvedSource "secret", "UnresolvedSource"
      EvalError.OverflowError "secret", "OverflowError"
      EvalError.UnboundParam("secret", []), "UnboundParam"
      EvalError.UnpinnedClock NowGrain.Date, "UnpinnedClock"
      EvalError.UnitMismatch("secret", Col "secret", "m", "s"), "UnitMismatch"
      EvalError.FunctionError("secret", "secret"), "FunctionError"
      EvalError.RecursiveFunction [ "secret" ], "RecursiveFunction"
      EvalError.ExpansionTooLarge("secret", 1), "ExpansionTooLarge"
      EvalError.InvalidKnots "secret", "InvalidKnots"
      EvalError.UnsupportedFit("secret", "secret"), "UnsupportedFit"
      EvalError.FitError "secret", "FitError"
      EvalError.KMeansError "secret", "KMeansError"
      EvalError.BootstrapError "secret", "BootstrapError"
      EvalError.DownsampleError "secret", "DownsampleError" ]

[<Tests>]
let evalErrorKindTests =
    testList
        "EvalError.kind"
        [

          testCase "every case's kind is pinned, and is its case's name with no detail"
          <| fun _ ->
              for e, expected in everyError do
                  Expect.equal (EvalError.kind e) expected expected
                  Expect.isFalse ((EvalError.kind e).Contains "secret") (expected + " carries no detail")

          testCase "every case of EvalError has a pinned kind, each kind its own"
          <| fun _ ->
              let caseName (e: EvalError) =
                  let case, _ =
                      Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(e, typeof<EvalError>)

                  case.Name

              let cases =
                  Microsoft.FSharp.Reflection.FSharpType.GetUnionCases typeof<EvalError>
                  |> Array.map _.Name
                  |> Set.ofArray

              Expect.equal (everyError |> List.map (fst >> caseName) |> Set.ofList) cases "one pinned row per case"
              Expect.hasLength (everyError |> List.map snd |> List.distinct) cases.Count "named apart" ]
