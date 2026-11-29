module Fuaran.Compute.Tests.KnotParamTests

// ============================================================================
//  Phase 744 — `Interpolate` reads its knots from a named parameter
//  (`docs/decisions/D0744.1.md`).
//
//  `ColExpr.InterpolateParam` is to `Interpolate` what `InParam` is to `InList`:
//  it resolves through the one list-param seam (`substituteListParams`) into the
//  literal form, so its answers, its knot refusal, its typing and its incremental
//  behaviour are the literal's. Held here: the law family green and replayable,
//  a go-red per wrong substitution port, the wire bytes of both forms, the codec's
//  refusals, the refusals by name, the census, and the registered query's read.
//
//  Phase 756 (`docs/decisions/D0756.1.md`): a value that is no knot list is
//  bound as it stands (`InterpolateBound`) and refused `TypeError` naming the
//  parameter; only a truly absent value is `UnboundParam`.
// ============================================================================

open Expecto
open Fuaran.Core
open Fuaran.Compute

let private failures (results: LawResult list) : string list =
    results
    |> List.filter (fun r -> not r.Passed)
    |> List.map (fun r -> r.Law + ": " + string r.Counterexample)

let private failedLaws (results: LawResult list) : string list =
    results |> List.filter (fun r -> not r.Passed) |> List.map _.Law

/// A wrong port: a substitution that reads each knot's cells in the other order.
let private swapped (env: Map<string, Cell list>) (p: Transform list) : Transform list =
    let swap (cells: Cell list) =
        cells
        |> List.chunkBySize 2
        |> List.collect (fun pair ->
            match pair with
            | [ x; y ] -> [ y; x ]
            | other -> other)

    Transform.substituteListParams (Map.map (fun _ cells -> swap cells) env) p

/// A wrong port: a substitution that binds an odd count by dropping its last cell.
let private lenient (env: Map<string, Cell list>) (p: Transform list) : Transform list =
    let even (cells: Cell list) =
        List.truncate (List.length cells / 2 * 2) cells

    Transform.substituteListParams (Map.map (fun _ cells -> even cells) env) p

let private table: Table =
    { Schema = [ Field.create "x" FloatType ]
      Columns = [ KitColumn.create "x" FloatType [ Float -1.0; Float 0.5; Null; Float 2.0; Float 9.0 ] ] }

let private curveCells = [ Int 0; Float 1.0; Float 1.5; Int 3; Int 2; Float -0.5 ]
let private curveKnots = [ 0.0, 1.0; 1.5, 3.0; 2.0, -0.5 ]

let private paramForm kind outside =
    [ Derive("y", InterpolateParam(Col "x", "curve", kind, outside)) ]

let private literalForm kind outside =
    [ Derive("y", Interpolate(Col "x", curveKnots, kind, outside)) ]

[<Tests>]
let tests =
    testList
        "Phase 744 - Interpolate reads its knots from a named parameter"
        [ testCase "KnotParamConformance.laws are green and replay identically"
          <| fun _ ->
              let results = KnotParamConformance.laws 7440 120
              Expect.isEmpty (failures results) "every knot-parameter law holds"
              Expect.equal (KnotParamConformance.laws 7440 120) results "same seed, identical report"

          testCase "go-red: a port that swaps a knot's coordinates fails the literal laws"
          <| fun _ ->
              let red = failedLaws (KnotParamConformance.lawsWith swapped 7440 120)

              Expect.contains
                  red
                  "a bound knot parameter evaluates byte-identically to the knots written literally, for every kind and outside rule"
                  "the answers differ"

              Expect.contains red "the substituted pipeline's wire string is the literal pipeline's" "the bytes differ"

          testCase "go-red: a port that substitutes nothing fails the literal laws and the census"
          <| fun _ ->
              let red = failedLaws (KnotParamConformance.lawsWith (fun _ p -> p) 7440 120)

              Expect.contains
                  red
                  "a bound knot parameter evaluates byte-identically to the knots written literally, for every kind and outside rule"
                  "an unsubstituted parameter is unbound"

              Expect.contains
                  red
                  "Transform.paramsOf names the knot parameter, and nothing once it is bound"
                  "the parameter survives binding"

          testCase "go-red: a port that binds an odd count fails the no-knot-list law"
          <| fun _ ->
              Expect.contains
                  (failedLaws (KnotParamConformance.lawsWith lenient 7440 120))
                  "a value that is no knot list is refused TypeError naming the parameter and the shape expected, over an empty frame too"
                  "an odd count must be refused, not bound"

          testCase "the bound parameter form evaluates byte-identically to the literal, every kind and outside rule"
          <| fun _ ->
              for kind in [ InterpKind.Linear; InterpKind.Step; InterpKind.MonotoneCubic ] do
                  for outside in [ InterpOutside.Clamp; InterpOutside.Null ] do
                      let bound =
                          Transform.substituteListParams (Map.ofList [ "curve", curveCells ]) (paramForm kind outside)

                      Expect.equal bound (literalForm kind outside) "substitution writes the literal form"

                      Expect.equal
                          (DataFrame.evalPipeline bound table)
                          (DataFrame.evalPipeline (literalForm kind outside) table)
                          "the same answer"

          testCase "the wire: the parameter form's bytes, and the literal's unchanged"
          <| fun _ ->
              Expect.equal
                  (DataFrameCodec.encodePipeline
                      [ Filter(InterpolateParam(Col "s", "curve", InterpKind.Linear, InterpOutside.Clamp)) ])
                  """[{"$type":"filter","pred":{"$type":"interpolate","expr":{"$type":"col","name":"s"},"kind":"linear","outside":"clamp","param":"curve"}}]"""
                  "param in place of knots, under the same tag"

              // The bytes the wire baseline has recorded for the literal form since Phase 596.
              Expect.equal
                  (DataFrameCodec.encodePipeline
                      [ Filter(Interpolate(Col "s", [ 1.5, 1.5 ], InterpKind.Linear, InterpOutside.Clamp)) ])
                  """[{"$type":"filter","pred":{"$type":"interpolate","expr":{"$type":"col","name":"s"},"kind":"linear","knots":[[1.5,1.5]],"outside":"clamp"}}]"""
                  "the literal form's bytes do not move"

              for kind in [ InterpKind.Linear; InterpKind.Step; InterpKind.MonotoneCubic ] do
                  for outside in [ InterpOutside.Clamp; InterpOutside.Null ] do
                      let p = paramForm kind outside
                      Expect.equal (DataFrameCodec.decodePipeline (DataFrameCodec.encodePipeline p)) (Ok p) "round trip"

          testCase "the codec takes exactly one of knots and param"
          <| fun _ ->
              let decode (members: string) =
                  DataFrameCodec.decodePipeline (
                      """[{"$type":"derive","name":"y","expr":{"$type":"interpolate","expr":{"$type":"col","name":"x"},"kind":"linear","outside":"clamp","""
                      + members
                      + "}}]"
                  )

              match decode "\"knots\":[[0,1],[1,2]],\"param\":\"curve\"" with
              | Error(MalformedShape m) -> Expect.stringContains m "exactly ONE" "both is ambiguous"
              | other -> failtestf "both members decoded as %A" other

              Expect.equal (decode "\"spare\":1") (Error(MissingField "knots")) "neither names the canonical member"

              Expect.equal
                  (decode "\"param\":\"curve\"")
                  (Ok [ Derive("y", InterpolateParam(Col "x", "curve", InterpKind.Linear, InterpOutside.Clamp)) ])
                  "the parameter form"

              // Phase 756: `value` is the cells a knot parameter is bound to, so it goes with `param` only.
              Expect.equal
                  (decode "\"param\":\"curve\",\"value\":[{\"$type\":\"Int\",\"value\":0}]")
                  (Ok
                      [ Derive(
                            "y",
                            InterpolateBound(Col "x", "curve", [ Int 0 ], InterpKind.Linear, InterpOutside.Clamp)
                        ) ])
                  "the misbound form"

              for members in [ "\"value\":[]"; "\"knots\":[[0,1],[1,2]],\"value\":[]" ] do
                  match decode members with
                  | Error(MalformedShape m) -> Expect.stringContains m "goes with \"param\"" "value without a parameter"
                  | other -> failtestf "%s decoded as %A" members other

          testCase "the wire: a value bound to the wrong shape carries its cells under value"
          <| fun _ ->
              let p =
                  [ Filter(
                        InterpolateBound(
                            Col "s",
                            "curve",
                            [ Int 0; Str "1"; Null ],
                            InterpKind.Step,
                            InterpOutside.Null
                        )
                    ) ]

              Expect.equal
                  (DataFrameCodec.encodePipeline p)
                  """[{"$type":"filter","pred":{"$type":"interpolate","expr":{"$type":"col","name":"s"},"kind":"step","outside":"null","param":"curve","value":[{"$type":"Int","value":0},{"$type":"Str","value":"1"},{"$type":"Null"}]}}]"""
                  "the parameter's document, with the cells as a lit carries them"

              Expect.equal (DataFrameCodec.decodePipeline (DataFrameCodec.encodePipeline p)) (Ok p) "round trip"

          testCase "refusals: the knot rule's detail, a value that is no knot list, and an unbound parameter"
          <| fun _ ->
              let p = paramForm InterpKind.Linear InterpOutside.Clamp

              let bind cells =
                  Transform.substituteListParams (Map.ofList [ "curve", cells ]) p

              Expect.equal
                  (DataFrame.evalPipeline (bind [ Int 0; Int 1 ]) table)
                  (Error(InvalidKnots "interpolate: 1 knot(s); a curve needs at least two"))
                  "one knot is the literal form's refusal, word for word"

              Expect.equal
                  (DataFrame.evalPipeline (bind [ Int 1; Int 0; Int 0; Int 2 ]) table)
                  (Error(InvalidKnots "interpolate: knot 1's x does not strictly increase on knot 0's"))
                  "a falling x"

              // Phase 756 (D756.1): a value that is no knot list is bound as it stands, and the step refuses
              // it a TypeError naming the parameter, the value's shape and the shape expected.
              let expected =
                  "not a knot list (an even count of int or float cells: x0, y0, x1, y1, ...)"

              for cells, shape in
                  [ [ Int 0; Int 1; Int 2 ], "3 cells, an odd count"
                    [ Int 0; Str "1"; Int 2; Int 3 ], "a list whose cell 1 is a string cell"
                    [ Int 0; Null; Int 2; Int 3 ], "a list whose cell 1 is a null cell"
                    [ Int 0; Int 1; Bool true ], "a list whose cell 2 is a bool cell" ] do
                  let bound = bind cells

                  Expect.equal
                      bound
                      [ Derive("y", InterpolateBound(Col "x", "curve", cells, InterpKind.Linear, InterpOutside.Clamp)) ]
                      "no knot list: bound as it stands"

                  Expect.isEmpty (Transform.paramsOf bound) "bound, so the parameter is read no more"

                  let refusal =
                      Error(TypeError("interpolate knots: param 'curve' is bound to " + shape + ", " + expected))

                  Expect.equal (DataFrame.evalPipeline bound table) refusal "the wrong shape is a TypeError"

                  Expect.equal
                      (DataFrame.evalPipeline
                          bound
                          { table with
                              Columns = [ KitColumn.create "x" FloatType [] ] })
                      refusal
                      "refused over an empty frame as over a full one"

              Expect.equal
                  (DataFrame.evalPipeline (bind []) table)
                  (Error(InvalidKnots "interpolate: 0 knot(s); a curve needs at least two"))
                  "an empty list is a knot list with no knots"

              Expect.equal
                  (DataFrame.evalPipelineInEnv (Map.ofList [ "k", Int 1 ]) p table)
                  (Error(UnboundParam("curve", [ "k" ])))
                  "unbound names the parameter and the bound set"

          testCase "a bound value built by hand over a knot list is that curve"
          <| fun _ ->
              let byHand =
                  [ Derive(
                        "y",
                        InterpolateBound(Col "x", "curve", curveCells, InterpKind.MonotoneCubic, InterpOutside.Null)
                    ) ]

              Expect.equal
                  (DataFrame.evalPipeline byHand table)
                  (DataFrame.evalPipeline (literalForm InterpKind.MonotoneCubic InterpOutside.Null) table)
                  "the value is read as the parameter's is"

          testCase "the census: paramsOf names the knot parameter, and the registered query reads it as a float list"
          <| fun _ ->
              let p =
                  [ Filter(Binary(Gt, Col "x", Param "floor"))
                    Derive("y", InterpolateParam(Col "x", "curve", InterpKind.Step, InterpOutside.Null)) ]

              Expect.equal (Transform.paramsOf p) [ "floor"; "curve" ] "both parameters, in order"

              Expect.equal
                  (ColExpr.paramsOf (InterpolateParam(Param "at", "curve", InterpKind.Linear, InterpOutside.Clamp)))
                  [ "at"; "curve" ]
                  "the operand's, then the knots'"

              let q: Query =
                  { Id = "curve"
                    Params =
                      [ { Name = "curve"
                          Type = FloatType
                          Required = true } ]
                    ResultSchema = [ Field.create "x" FloatType; Field.create "y" FloatType ]
                    Effect =
                      { Host = ReadsHost
                        Determinism = Effect.network }
                    Source = Ref "points"
                    TimeoutMs = None
                    PageSize = None
                    Where = []
                    OrderBy = [] }

              let pq: PipelineQuery =
                  { Query = q
                    Pipeline =
                      [ Derive("y", InterpolateParam(Col "x", "curve", InterpKind.Linear, InterpOutside.Clamp)) ]
                    Sources = Map.ofList [ "points", [ Field.create "x" FloatType ] ] }

              Expect.equal
                  (PipelineQuery.paramReads pq)
                  [ "curve", ParamRead.List(Some FloatType) ]
                  "a list read of floats"

              let bound =
                  PipelineQuery.substitute
                      [ "curve", Float 0.0
                        "curve", Float 1.0
                        "curve", Float 2.0
                        "curve", Float 3.0 ]
                      pq

              Expect.equal
                  bound.Pipeline
                  [ Derive("y", Interpolate(Col "x", [ 0.0, 1.0; 2.0, 3.0 ], InterpKind.Linear, InterpOutside.Clamp)) ]
                  "every binding of the name, in order, two to a knot"

              // Phase 756: an odd count through the registered route is bound as it stands, as anywhere.
              Expect.equal
                  (PipelineQuery.substitute [ "curve", Float 0.0; "curve", Float 1.0; "curve", Float 2.0 ] pq).Pipeline
                  [ Derive(
                        "y",
                        InterpolateBound(
                            Col "x",
                            "curve",
                            [ Float 0.0; Float 1.0; Float 2.0 ],
                            InterpKind.Linear,
                            InterpOutside.Clamp
                        )
                    ) ]
                  "the wrong shape reaches the resolver, which refuses it TypeError"

          testCase "the static walks read the parameter form as the literal: a float, and the operand's columns"
          <| fun _ ->
              let p = paramForm InterpKind.MonotoneCubic InterpOutside.Null

              Expect.equal
                  (SchemaWalk.ofPipeline table.Schema p)
                  (SchemaWalk.ofPipeline table.Schema (literalForm InterpKind.MonotoneCubic InterpOutside.Null))
                  "the walk answers one schema for both forms" ]
