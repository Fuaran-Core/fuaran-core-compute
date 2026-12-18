namespace Fuaran.Compute

// ============================================================================
//  The declarations of the pipeline's members (Phase 623, docs/decisions/D0623.1.md).
//
//  One declaration per case of the six closed unions a pipeline document is written in: `Transform`,
//  `AggFn`, `WindowFn`, `ScalarFn`, `FitFamily` and `FitLink`. What a declaration states is DERIVED
//  from this repository's sources, never typed:
//
//    * the wire token (the operation's member) is what the encoder writes for a sample of the case;
//    * the member names are the members the encoder writes for the case's samples;
//    * a member is required exactly when the decoder refuses the case's minimal sample without it, or
//      the evaluator refuses what the decoder then reads where it answers the sample itself;
//    * an optional member's default is what the encoder writes for what the decoder reads without it;
//    * a closed set of names is the set of tokens the encoder writes for every case of its union (a
//      case the encoder writes no token for takes the token the hand table names for it, held to the
//      decoder reading that token as that case);
//    * the exactness is the join of the marks the static schema walk reaches over a sample step;
//    * the wire shape (the definition hash's `returns`) is each member's JSON kind, as encoded.
//
//  What the hand table below adds is only what a reading of the sources cannot settle (D623.1):
//  which kind each member is (a parameter, a role, or carried by the document), its wire type as
//  words, and its range. A member the encoder writes that the table does not classify, or one the
//  table classifies that the encoder never writes, derives no declaration: the finding names it.
// ============================================================================

open System
open Fuaran.Core
open Microsoft.FSharp.Reflection

/// The six closed unions a pipeline member is a case of; a card's id is `compute.<group>.<token>`.
[<RequireQualifiedAccess>]
type internal PipelineGroup =
    | Transform
    | AggFn
    | WindowFn
    | ScalarFn
    | FitFamily
    | FitLink

    member g.Name =
        match g with
        | Transform -> "Transform"
        | AggFn -> "AggFn"
        | WindowFn -> "WindowFn"
        | ScalarFn -> "ScalarFn"
        | FitFamily -> "FitFamily"
        | FitLink -> "FitLink"

/// The sources one derivation reads: the encoder and decoder of a step, the evaluator over the sample
/// table, and the static walk of a pipeline. The published derivation reads this repository's own
/// (`PipelineDeclarations.sources`); the suite passes changed ones and watches the declarations move.
type internal PipelineSources =
    { Encode: Transform -> JVal
      Decode: JVal -> Result<Transform, string>
      Evaluate: Transform -> Result<unit, string>
      Walk: Transform list -> SchemaKnowledge }

/// One case of a group: its CLR case name, the samples it is encoded from (every optional member
/// present, across them all) and its minimal sample (every optional member absent).
type internal Sampled<'T> =
    { Case: string
      Full: 'T list
      Minimal: 'T }

/// A case that derives no declaration, and why.
type internal Finding =
    { Group: string
      Case: string
      Reasons: string list }

module internal PipelineDeclarations =

    /// The package the cards are published under.
    [<Literal>]
    let Package = "Fuaran.Compute.DataFrame.Describe"

    /// The path the cards' ids are derived under (`compute.<group>.<token>`).
    [<Literal>]
    let Path = "Fuaran.Compute"

    /// What carries a carried member, as the derivation's assumption line names it.
    [<Literal>]
    let Document = "the pipeline document"

    // ---- the samples ---------------------------------------------------------

    let private field (name: string) (ty: ColumnType) : Field = Field.create name ty

    /// The input schema every sample step is walked over: a group key, three numbers and a weight,
    /// each marked pinned by the walk, as an input field is.
    let schema: Field list =
        [ field "g" StringType
          field "x" FloatType
          field "y" FloatType
          field "w" FloatType
          field "c" StringType ]

    let private column (name: string) (ty: ColumnType) (cells: Cell list) =
        match Column.ofCells name ty cells with
        | Ok c -> c
        | Error e -> failwithf "the sample column `%s` cannot be built: %A" name e

    /// The sample table every minimal step is evaluated over: two groups of three rows, enough for a
    /// fit of one predictor, a two-cluster k-means and a pivot per group.
    let table: Table =
        { Schema = schema
          Columns =
            [ column "g" StringType [ Str "a"; Str "a"; Str "a"; Str "b"; Str "b"; Str "b" ]
              column "x" FloatType [ Float 1.0; Float 2.0; Float 3.0; Float 4.0; Float 5.0; Float 7.0 ]
              column "y" FloatType [ Float 2.5; Float 3.5; Float 6.5; Float 8.0; Float 9.5; Float 14.0 ]
              column "w" FloatType [ Float 1.0; Float 2.0; Float 1.0; Float 1.0; Float 2.0; Float 1.0 ]
              column "c" StringType [ Str "k"; Str "m"; Str "k"; Str "m"; Str "k"; Str "m" ] ] }

    let private source: DataSource = Embedded table

    let private agg (fn: AggFn) : Agg =
        { Name = "a"
          Fn = fn
          Of = "x"
          Weight = if Column.isWeighted fn then Some "w" else None }

    let private fitSpec (family: FitFamily) (link: FitLink) : FitSpec =
        { Response = "y"
          Predictors = [ "x", Col "x" ]
          Intercept = true
          GroupBy = [ "g" ]
          Weights = None
          Offset = None
          Ridge = None
          Family = family
          Link = link
          Control =
            { MaxIter = Slot.Lit 25
              Tol = Slot.Lit 1e-8 }
          Output = FitOutput.Coefficients
          StdErrors = FitStdErrors.Classical }

    /// A fit with every optional member the family admits present.
    let private fitFull (family: FitFamily) : FitSpec =
        { fitSpec family FitLink.Log with
            Weights = Some "w"
            Offset = Some(Col "x")
            Ridge = Some(Slot.Lit 0.5)
            StdErrors = FitStdErrors.HC3 }

    let private window (fn: WindowFn) : Transform =
        Window
            { PartitionBy = [ "g" ]
              OrderBy = [ "x", SortDir.Asc ]
              Fn = fn
              Of = "x"
              As = "r" }

    let private kmeans (seed: int64) : KMeansSpec =
        { GroupBy = [ "g" ]
          Features = [ "x", Col "x"; "y", Col "y" ]
          Standardise = true
          K = Slot.Lit 2
          Restarts = 2
          MaxIterations = 25
          Seed = Slot.Lit seed
          Silhouette = true
          Output = KMeansOutput.Assignments }

    let private bootstrap (cluster: string option) (level: float option) : BootstrapSpec =
        { GroupBy = [ "g" ]
          Cluster = cluster
          Replicates = Slot.Lit 10
          Seed = Slot.Lit 7L
          Aggregates = [ agg AggFn.Mean ]
          Level = level
          Output = BootstrapOutput.Summary }

    let private one (case: string) (sample: 'T) : Sampled<'T> =
        { Case = case
          Full = [ sample ]
          Minimal = sample }

    let private fitOf (family: FitFamily) (link: FitLink) = Fit(fitSpec family link)

    /// Every `Transform` case, each with its samples.
    let transforms: Sampled<Transform> list =
        [ one "Filter" (Filter(Binary(BinOp.Gt, Col "x", Lit(Float 0.0))))
          one "Project" (Project [ "x", "z" ])
          one "Derive" (Transform.Derive("z", Binary(BinOp.Add, Col "x", Col "y")))
          one "GroupBy" (GroupBy([ "g" ], [ agg AggFn.Sum ]))
          one "Join" (Join(source, [ "g", "g" ], JoinKind.Inner))
          { Case = "Window"
            Full = [ window WindowFn.RowNumber; window (WindowFn.NTile 2) ]
            Minimal = window WindowFn.RowNumber }
          one
              "Pivot"
              (Pivot
                  { Index = [ "g" ]
                    On = "c"
                    Values = "x"
                    Agg = AggFn.Sum })
          one "Unpivot" (Unpivot([ "g" ], [ "x"; "y" ]))
          one "Sort" (Sort [ Slot.Lit "x", SortDir.Desc ])
          one "Distinct" Distinct
          one "Limit" (Limit(Slot.Lit 1, Slot.Lit 0))
          one "Union" (Union source)
          one "Intersect" (Intersect source)
          one "Except" (Except source)
          { Case = "Define"
            Full =
              [ Define
                    { Name = "twice"
                      Params =
                        [ { Name = "v"
                            Default = Some(Slot.Lit(Float 1.0)) } ]
                      Body = Binary(BinOp.Mul, Arg "v", Lit(Float 2.0)) } ]
            Minimal =
              Define
                  { Name = "twice"
                    Params = [ { Name = "v"; Default = None } ]
                    Body = Binary(BinOp.Mul, Arg "v", Lit(Float 2.0)) } }
          { Case = "Fit"
            Full =
              [ Fit(fitFull (FitFamily.Tweedie 1.5))
                Fit(fitFull (FitFamily.NegativeBinomial(Some 2.0))) ]
            Minimal = fitOf FitFamily.Gaussian FitLink.Identity }
          { Case = "Predict"
            Full =
              [ Predict
                    { Fit = fitSpec FitFamily.Gaussian FitLink.Identity
                      Model = PredictModel.Training source
                      Scale = PredictScale.Response
                      Interval =
                        Some
                            { Kind = IntervalKind.Confidence
                              Level = Slot.Lit 0.95 } } ]
            Minimal =
              Predict
                  { Fit = fitSpec FitFamily.Gaussian FitLink.Identity
                    Model = PredictModel.Training source
                    Scale = PredictScale.Response
                    Interval = None } }
          one "KMeans" (KMeans(kmeans 11L))
          { Case = "Bootstrap"
            Full = [ Bootstrap(bootstrap (Some "c") (Some 0.9)) ]
            Minimal = Bootstrap(bootstrap None None) }
          { Case = "Lttb"
            Full =
              [ Lttb
                    { LttbSpec.create "x" "y" 4 with
                        Withheld = Some "c" } ]
            Minimal = Lttb(LttbSpec.create "x" "y" 4) }
          { Case = "EnvelopeBin"
            Full =
              [ EnvelopeBin
                    { EnvelopeBinSpec.create "x" "y" 2 with
                        Withheld = Some "c" } ]
            Minimal = EnvelopeBin(EnvelopeBinSpec.create "x" "y" 2) } ]

    /// The CLR case name of a union value.
    let private caseName (v: 'T) : string =
        let case, _ = FSharpValue.GetUnionFields(v, typeof<'T>, true)
        case.Name

    let private named (xs: 'T list) : Sampled<'T> list =
        xs |> List.map (fun x -> one (caseName x) x)

    /// Every `AggFn` case.
    let aggFns: Sampled<AggFn> list =
        named
            [ AggFn.Sum
              AggFn.Mean
              AggFn.Min
              AggFn.Max
              AggFn.Count
              AggFn.Median
              AggFn.StdDev
              AggFn.First
              AggFn.Last
              AggFn.CountDistinct
              AggFn.WeightedSum
              AggFn.WeightedMean
              AggFn.WeightedVariance
              AggFn.EffectiveN ]

    /// Every `WindowFn` case.
    let windowFns: Sampled<WindowFn> list =
        named
            [ WindowFn.RowNumber
              WindowFn.Rank
              WindowFn.Lag
              WindowFn.Lead
              WindowFn.CumulSum
              WindowFn.RollingMean
              WindowFn.DenseRank
              WindowFn.CompetitionRank
              WindowFn.NTile 2
              WindowFn.CumulMax
              WindowFn.CumulMin
              WindowFn.RollingSum ]

    /// Every `ScalarFn` case.
    let scalarFns: Sampled<ScalarFn> list =
        named
            [ ScalarFn.Abs
              ScalarFn.Round
              ScalarFn.Floor
              ScalarFn.Ceil
              ScalarFn.Length
              ScalarFn.Lower
              ScalarFn.Upper
              ScalarFn.Substr
              ScalarFn.DatePart
              ScalarFn.Concat
              ScalarFn.Trim
              ScalarFn.Replace
              ScalarFn.DateDiffDays
              ScalarFn.Sqrt
              ScalarFn.Least
              ScalarFn.Greatest
              ScalarFn.IndexOf
              ScalarFn.Pow
              ScalarFn.Exp
              ScalarFn.Ln
              ScalarFn.Log10
              ScalarFn.DateTrunc ]

    /// Every `FitFamily` case.
    let fitFamilies: Sampled<FitFamily> list =
        [ one "Gaussian" FitFamily.Gaussian
          one "Poisson" FitFamily.Poisson
          one "Gamma" FitFamily.Gamma
          one "Tweedie" (FitFamily.Tweedie 1.5)
          one "QuasiPoisson" FitFamily.QuasiPoisson
          one "Binomial" FitFamily.Binomial
          one "QuasiBinomial" FitFamily.QuasiBinomial
          one "InverseGaussian" FitFamily.InverseGaussian
          { Case = "NegativeBinomial"
            Full = [ FitFamily.NegativeBinomial(Some 2.0) ]
            Minimal = FitFamily.NegativeBinomial None } ]

    /// Every `FitLink` case.
    let fitLinks: Sampled<FitLink> list =
        named
            [ FitLink.Identity
              FitLink.Log
              FitLink.Logit
              FitLink.Probit
              FitLink.Cloglog
              FitLink.Inverse
              FitLink.InverseSquare
              FitLink.Sqrt ]

    // ---- reading the encoder ---------------------------------------------------

    let private members (v: JVal) : (string * JVal) list =
        match v with
        | JObj ms -> ms
        | JStr _
        | JInt _
        | JBool _
        | JFloat _
        | JArr _ -> []

    let private memberOf (name: string) (v: JVal) : JVal option =
        members v |> List.tryFind (fst >> (=) name) |> Option.map snd

    let private textOf (name: string) (v: JVal) : string option =
        match memberOf name v with
        | Some(JStr s) -> Some s
        | Some(JInt _ | JBool _ | JFloat _ | JArr _ | JObj _)
        | None -> None

    let private without (name: string) (v: JVal) : JVal =
        match v with
        | JObj ms -> JObj(ms |> List.filter (fst >> (<>) name))
        | other -> other

    let private withMember (name: string) (value: JVal) (v: JVal) : JVal =
        match v with
        | JObj ms -> JObj((ms |> List.filter (fst >> (<>) name)) @ [ name, value ])
        | other -> other

    /// The JSON kind of an encoded value, as the wire shape records it.
    let private kindOf (v: JVal) : string =
        match v with
        | JStr _ -> "string"
        | JInt _
        | JFloat _ -> "number"
        | JBool _ -> "boolean"
        | JArr _ -> "array"
        | JObj _ -> "object"

    /// The step a value of a group is written in.
    let private aggStep (fn: AggFn) : Transform = GroupBy([ "g" ], [ agg fn ])

    let private scalarStep (fn: ScalarFn) : Transform =
        Transform.Derive("z", ApplyFn(fn, [ Col "x" ]))

    let private familyStep (family: FitFamily) : Transform = fitOf family FitLink.Identity

    let private linkStep (link: FitLink) : Transform = fitOf FitFamily.Gaussian link

    /// The member that names a group's case, in the object `focus` reads.
    let private tokenMember (group: PipelineGroup) : string =
        match group with
        | PipelineGroup.Transform -> "$type"
        | PipelineGroup.AggFn
        | PipelineGroup.WindowFn
        | PipelineGroup.ScalarFn -> "fn"
        | PipelineGroup.FitFamily -> "family"
        | PipelineGroup.FitLink -> "link"

    /// The object of an encoded step a group's members are read from.
    let private focus (group: PipelineGroup) (step: JVal) : JVal =
        match group with
        | PipelineGroup.AggFn ->
            match memberOf "aggs" step with
            | Some(JArr [ a ]) -> a
            | Some _
            | None -> JObj []
        | PipelineGroup.ScalarFn -> defaultArg (memberOf "expr" step) (JObj [])
        | PipelineGroup.Transform
        | PipelineGroup.WindowFn
        | PipelineGroup.FitFamily
        | PipelineGroup.FitLink -> step

    /// The encoded step with the object `focus` reads replaced.
    let private refocus (group: PipelineGroup) (step: JVal) (inner: JVal) : JVal =
        match group with
        | PipelineGroup.AggFn -> withMember "aggs" (JArr [ inner ]) step
        | PipelineGroup.ScalarFn -> withMember "expr" inner step
        | PipelineGroup.Transform
        | PipelineGroup.WindowFn
        | PipelineGroup.FitFamily
        | PipelineGroup.FitLink -> inner

    /// The members a group's container writes for every case, which a case's own members exclude: the
    /// window, the fit, the aggregate's token and the apply's tag.
    let private containerMembers (src: PipelineSources) (group: PipelineGroup) : Set<string> =
        let names (step: Transform) =
            members (focus group (src.Encode step)) |> List.map fst |> Set.ofList

        match group with
        | PipelineGroup.Transform -> set [ "$type" ]
        | PipelineGroup.AggFn -> set [ "fn" ]
        | PipelineGroup.ScalarFn -> set [ "$type"; "fn" ]
        | PipelineGroup.WindowFn -> names (window WindowFn.RowNumber)
        | PipelineGroup.FitFamily -> names (familyStep FitFamily.Gaussian)
        | PipelineGroup.FitLink -> names (linkStep FitLink.Identity)

    /// The step a value of a group is written in, for a boxed value of the group's union.
    let private stepOf (group: PipelineGroup) (v: obj) : Transform =
        match group, v with
        | PipelineGroup.Transform, (:? Transform as t) -> t
        | PipelineGroup.AggFn, (:? AggFn as f) -> aggStep f
        | PipelineGroup.WindowFn, (:? WindowFn as f) -> window f
        | PipelineGroup.ScalarFn, (:? ScalarFn as f) -> scalarStep f
        | PipelineGroup.FitFamily, (:? FitFamily as f) -> familyStep f
        | PipelineGroup.FitLink, (:? FitLink as f) -> linkStep f
        | _ -> failwithf "a %s sample is not a %s" group.Name group.Name

    // ---- the closed sets of names, each the encoder's tokens for every case of its union ----------

    let private nullary<'T> () : 'T list =
        FSharpType.GetUnionCases(typeof<'T>, true)
        |> Array.filter (fun c -> c.GetFields().Length = 0)
        |> Array.map (fun c -> FSharpValue.MakeUnion(c, [||], true) :?> 'T)
        |> List.ofArray

    /// The tokens one member takes over a set of steps, one per step in order: what the encoder writes,
    /// or for a step it writes none for, `omitted`, held to the decoder reading `omitted` as that step.
    let private tokens
        (src: PipelineSources)
        (memberName: string)
        (omitted: string option)
        (steps: Transform list)
        : Result<string list, string> =
        let one (step: Transform) : Result<string, string> =
            let doc = src.Encode step

            match textOf memberName doc, omitted with
            | Some token, _ -> Ok token
            | None, None ->
                Error(
                    sprintf
                        "the encoder writes no `%s` for one case, and the hand table names no token for it"
                        memberName
                )
            | None, Some token ->
                match src.Decode(withMember memberName (JStr token) doc) with
                | Ok read when src.Encode read = doc -> Ok token
                | Ok _
                | Error _ ->
                    Error(
                        sprintf
                            "the hand table names `%s` for the case the encoder writes no `%s` for, and the decoder does not read it as that case"
                            token
                            memberName
                    )

        steps
        |> List.fold
            (fun acc step ->
                match acc, one step with
                | Ok xs, Ok t -> Ok(xs @ [ t ])
                | Error e, _
                | _, Error e -> Error e)
            (Ok [])
        |> Result.map List.distinct

    let private fitWith (f: FitSpec -> FitSpec) =
        Fit(f (fitSpec FitFamily.Gaussian FitLink.Identity))

    /// Every closed set a parameter names, by the name the hand table uses for it.
    let private closedSet (src: PipelineSources) (set': string) (omitted: string option) : Result<string list, string> =
        match set' with
        | "fitFamily" ->
            fitFamilies
            |> List.collect _.Full
            |> List.map familyStep
            |> tokens src "family" omitted
        | "fitLink" -> fitLinks |> List.map (_.Minimal >> linkStep) |> tokens src "link" omitted
        | "fitOutput" ->
            nullary<FitOutput> ()
            |> List.map (fun o -> fitWith (fun s -> { s with Output = o }))
            |> tokens src "output" omitted
        | "fitStdErrors" ->
            nullary<FitStdErrors> ()
            |> List.map (fun e -> fitWith (fun s -> { s with StdErrors = e }))
            |> tokens src "stdErrors" omitted
        | "joinKind" ->
            nullary<JoinKind> ()
            |> List.map (fun k -> Join(source, [ "g", "g" ], k))
            |> tokens src "how" omitted
        | "windowFn" -> windowFns |> List.map (_.Minimal >> window) |> tokens src "fn" omitted
        | "pivotAgg" ->
            // A pivot carries no weight column, so the weighted aggregates are no name it admits (D617.1
            // item 5): the set is the aggregates Core's `Column.isWeighted` does not mark.
            aggFns
            |> List.map _.Minimal
            |> List.filter (Column.isWeighted >> not)
            |> List.map (fun f ->
                Pivot
                    { Index = [ "g" ]
                      On = "c"
                      Values = "x"
                      Agg = f })
            |> tokens src "agg" omitted
        | "predictScale" ->
            nullary<PredictScale> ()
            |> List.map (fun s ->
                Predict
                    { Fit = fitSpec FitFamily.Gaussian FitLink.Identity
                      Model = PredictModel.Training source
                      Scale = s
                      Interval = None })
            |> tokens src "scale" omitted
        | "kmeansOutput" ->
            nullary<KMeansOutput> ()
            |> List.map (fun o -> KMeans { kmeans 1L with Output = o })
            |> tokens src "output" omitted
        | "bootstrapOutput" ->
            nullary<BootstrapOutput> ()
            |> List.map (fun o -> Bootstrap { bootstrap None None with Output = o })
            |> tokens src "output" omitted
        | other -> Error(sprintf "no closed set is named `%s`" other)

    // ---- the hand table: each member's kind, wire type and range (D623.1) ------------------------

    /// A member the hand table classifies; a closed set is named, its tokens derived.
    type private Row =
        | Param of wire: string * Describe.ParameterType
        | Names of wire: string * set': string * omitted: string option
        | RoleOf of wire: string * Describe.Role * many: bool * Describe.Level list
        | Carried of wire: string

    let private num = [ Describe.Level.Numeric ]
    let private text = Describe.ParameterType.String []
    let private real lo hi = Describe.ParameterType.Number(lo, hi)

    /// A 32-bit integer from `lo`: the wire type bounds it above at `Int32.MaxValue`, so the card states
    /// that bound rather than leave a refusal to the reader's range.
    let private int32From (lo: int) =
        Describe.ParameterType.Integer(Some lo, Some Int32.MaxValue)

    /// A 64-bit integer: no bound a card's integer can state (the card says the limit in words).
    let private int64Any = Describe.ParameterType.Integer(None, None)

    /// The rows of one case, by member name. The group's own rows are shared by its cases.
    let private rows (group: PipelineGroup) (token: string) : Map<string, Row> =
        match group with
        | PipelineGroup.Transform ->
            match token with
            | "filter" -> [ "pred", Carried "expr" ]
            | "project" -> [ "columns", Carried "array of {a: input column, b: output column}" ]
            | "derive" -> [ "expr", Carried "expr"; "name", Param("string", text) ]
            | "groupBy" -> [ "aggs", Carried "array of agg"; "keys", Carried "names" ]
            | "join" ->
                [ "how", Names("join kind", "joinKind", None)
                  "on", Carried "array of {a: left column, b: right column}"
                  "source", Carried "source" ]
            | "window" ->
                [ "as", Param("string", text)
                  "fn", Names("window function", "windowFn", None)
                  "n", Param("int32", int32From 1)
                  "of", Param("string", text)
                  "orderBy", Carried "array of {column, dir}"
                  "partitionBy", Carried "names" ]
            | "pivot" ->
                [ "agg", Names("aggregate", "pivotAgg", None)
                  "index", Carried "names"
                  "on", Param("string", text)
                  "values", Param("string", text) ]
            | "unpivot" -> [ "idVars", Carried "names"; "valueVars", Carried "names" ]
            | "sort" -> [ "by", Carried "array of {column: slot<string>, dir}" ]
            | "distinct" -> []
            | "limit" ->
                [ "n", Param("slot<int32>", int32From 0)
                  "offset", Param("slot<int32>", int32From 0) ]
            | "union"
            | "intersect"
            | "except" -> [ "source", Carried "source" ]
            | "define" ->
                [ "body", Carried "expr"
                  "name", Param("string", text)
                  "params", Carried "array of {name, default: slot<cell>?}" ]
            | "fit" ->
                [ "control", Carried "{maxIter: slot<int32>, tol: slot<real>}"
                  "family", Names("fit family", "fitFamily", None)
                  "groupBy", Carried "names"
                  "intercept", Param("boolean", Describe.ParameterType.Boolean)
                  "link", Names("fit link", "fitLink", None)
                  "offset", Carried "expr"
                  "output", Names("fit output", "fitOutput", None)
                  "power", Param("real", real None None)
                  "predictors", RoleOf("array of {name, expr}", Describe.Role.Features, true, num)
                  "response", Param("string", text)
                  "ridge", Param("slot<real>", real (Some 0.0) None)
                  "stdErrors", Names("standard errors", "fitStdErrors", Some "classical")
                  "theta", Param("real", real (Some 0.0) None)
                  "weights", RoleOf("string", Describe.Role.Weight, false, num) ]
            | "predict" ->
                [ "fit", Carried "object of the fit step's members"
                  "interval", Carried "{kind: confidence | prediction, level: slot<real>}"
                  "model", Carried "{from: training | coefficients, source}"
                  "scale", Names("predict scale", "predictScale", None) ]
            | "kmeans" ->
                [ "features", RoleOf("array of {name, expr}", Describe.Role.Features, true, num)
                  "groupBy", Carried "names"
                  "k", Param("slot<int32>", int32From 2)
                  "maxIterations", Param("int32", int32From 1)
                  "output", Names("k-means output", "kmeansOutput", None)
                  "restarts", Param("int32", int32From 1)
                  "seed", Param("slot<int64>", int64Any)
                  "silhouette", Param("boolean", Describe.ParameterType.Boolean)
                  "standardise", Param("boolean", Describe.ParameterType.Boolean) ]
            | "bootstrap" ->
                [ "aggregates", Carried "array of agg"
                  "cluster", Param("string", text)
                  "groupBy", Carried "names"
                  "level", Param("real", real (Some 0.0) (Some 1.0))
                  "output", Names("bootstrap output", "bootstrapOutput", None)
                  "replicates", Param("slot<int32>", int32From 1)
                  "seed", Param("slot<int64>", int64Any) ]
            | "lttb" ->
                [ "threshold", Param("slot<int32>", int32From 3)
                  "withheld", Param("string", text)
                  "x", Param("string", text)
                  "y", Param("string", text) ]
            | "envelopeBin" ->
                [ "buckets", Param("slot<int32>", int32From 1)
                  "withheld", Param("string", text)
                  "x", Param("string", text)
                  "y", Param("string", text) ]
            | _ -> []
        | PipelineGroup.AggFn ->
            [ "name", Param("string", text)
              "of", Param("string", text)
              "weight", RoleOf("string", Describe.Role.Weight, false, num) ]
        | PipelineGroup.WindowFn -> [ "n", Param("int32", int32From 1) ]
        | PipelineGroup.ScalarFn -> [ "args", Carried "array of expr" ]
        | PipelineGroup.FitFamily ->
            [ "power", Param("real", real None None)
              "theta", Param("real", real (Some 0.0) None) ]
        | PipelineGroup.FitLink -> []
        |> Map.ofList

    // ---- the derivation ------------------------------------------------------------------------

    /// A default as a card states it, from the value the encoder writes.
    let private defaultOf (v: JVal) : Describe.DefaultValue option =
        match v with
        | JInt i -> Some(Describe.DefaultValue.Integer i)
        | JFloat f -> Some(Describe.DefaultValue.Number f)
        | JBool b -> Some(Describe.DefaultValue.Boolean b)
        | JStr s -> Some(Describe.DefaultValue.String s)
        | JArr _
        | JObj _ -> None

    /// Whether the minimal step needs `name`, and if it does not, what the decoder reads in its place:
    /// `Ok None` required; `Ok(Some v)` optional, the encoder writing `v` for what the decoder read.
    let private presence
        (src: PipelineSources)
        (group: PipelineGroup)
        (minimal: Transform)
        (name: string)
        : bool * JVal option =
        let doc = src.Encode minimal
        let stripped = refocus group doc (without name (focus group doc))

        match src.Decode stripped with
        | Error _ -> true, None
        | Ok read ->
            match src.Evaluate minimal, src.Evaluate read with
            | Ok(), Error _ -> true, None
            | _ -> false, memberOf name (focus group (src.Encode read))

    /// The declaration of one case, derived from the sources; or every reason it cannot be.
    let declare
        (src: PipelineSources)
        (group: PipelineGroup)
        (sampled: Sampled<obj>)
        (refusals: string list)
        : Result<Describe.Declaration, Finding> =
        let fault (reasons: string list) =
            Error
                { Group = group.Name
                  Case = sampled.Case
                  Reasons = reasons }

        let container = containerMembers src group
        let fullSteps = sampled.Full |> List.map (stepOf group)
        let minimalStep = stepOf group sampled.Minimal
        let read (step: Transform) = focus group (src.Encode step)

        let tokens =
            fullSteps @ [ minimalStep ]
            |> List.map (read >> textOf (tokenMember group))
            |> List.distinct

        let own (step: Transform) =
            members (read step) |> List.filter (fun (n, _) -> not (container.Contains n))

        match tokens with
        | [ Some token ] ->
            let encoded =
                fullSteps |> List.collect own |> List.distinctBy fst |> List.sortBy fst

            let inMinimal = own minimalStep |> List.map fst |> Set.ofList
            let table = rows group token
            let names = encoded |> List.map fst |> Set.ofList
            let classified = table |> Map.keys |> Set.ofSeq
            let unclassified = Set.difference names classified

            // A step's table is its own, so a row the encoder never writes is a fault; a group's table is
            // shared by its cases (an unweighted aggregate writes no `weight`), so only a step's is held.
            let unwritten =
                if group = PipelineGroup.Transform then
                    Set.difference classified names
                else
                    Set.empty

            let absentFromFull = Set.difference inMinimal names

            let kindFaults =
                [ for name, value in encoded do
                      match Map.tryFind name table with
                      | Some(Param(_, Describe.ParameterType.Boolean)) when kindOf value <> "boolean" ->
                          yield sprintf "`%s` is declared a boolean and is written as a %s" name (kindOf value)
                      | Some(Param(_, Describe.ParameterType.String _))
                      | Some(Names _) when kindOf value <> "string" ->
                          yield sprintf "`%s` is declared a string and is written as a %s" name (kindOf value)
                      | Some(Param(_, (Describe.ParameterType.Integer _ | Describe.ParameterType.Number _))) when
                          kindOf value <> "number" && kindOf value <> "string"
                          ->
                          yield sprintf "`%s` is declared a number and is written as a %s" name (kindOf value)
                      | Some _
                      | None -> () ]

            let sets =
                [ for name in names do
                      match Map.tryFind name table with
                      | Some(Names(_, s, omitted)) -> yield name, closedSet src s omitted
                      | Some(Param _ | RoleOf _ | Carried _)
                      | None -> () ]

            let setFaults =
                sets
                |> List.choose (fun (n, r) ->
                    match r with
                    | Error e -> Some(sprintf "`%s`: %s" n e)
                    | Ok _ -> None)

            let reasons =
                [ for n in unclassified do
                      yield sprintf "the encoder writes `%s`, which the hand table does not classify" n
                  for n in unwritten do
                      yield sprintf "the hand table classifies `%s`, which the encoder never writes for %s" n token
                  for n in absentFromFull do
                      yield sprintf "the minimal sample writes `%s`, which no full sample does" n ]
                @ kindFaults
                @ setFaults

            let marks =
                fullSteps
                |> List.collect (fun step -> SchemaWalk.columns (src.Walk [ step ]))
                |> List.map _.Exactness

            let reasons =
                if marks.IsEmpty then
                    reasons
                    @ [ sprintf "the static walk of the %s sample knows no output column" token ]
                else
                    reasons

            if not reasons.IsEmpty then
                fault reasons
            else
                let admissible =
                    sets
                    |> List.choose (fun (n, r) ->
                        match r with
                        | Ok xs -> Some(n, xs)
                        | Error _ -> None)
                    |> Map.ofList

                let declared (name: string) : Describe.Member =
                    let required, written =
                        if inMinimal.Contains name then
                            presence src group minimalStep name
                        else
                            false, None

                    let wire, kind, omitted =
                        match table.[name] with
                        | Param(w, pt) -> w, Describe.MemberKind.Parameter pt, None
                        | Names(w, _, omitted) ->
                            w, Describe.MemberKind.Parameter(Describe.ParameterType.String admissible.[name]), omitted
                        | RoleOf(w, r, many, levels) -> w, Describe.MemberKind.Role(r, many, levels), None
                        | Carried w -> w, Describe.MemberKind.Carried, None

                    let fallback =
                        match kind with
                        | Describe.MemberKind.Parameter _ when not required ->
                            match written with
                            | Some v -> defaultOf v
                            | None -> omitted |> Option.map Describe.DefaultValue.String
                        | Describe.MemberKind.Parameter _
                        | Describe.MemberKind.Role _
                        | Describe.MemberKind.Carried
                        | Describe.MemberKind.Host -> None

                    { Name = name
                      Wire = wire
                      Kind = kind
                      Required = required
                      Default = fallback }

                let exactness =
                    match List.fold ColumnKnowledge.joinExactness Exactness.Pinned marks with
                    | Exactness.Pinned -> Describe.Exactness.Pinned
                    | Exactness.HostRounded -> Describe.Exactness.HostRounded

                let seed =
                    if group = PipelineGroup.Transform && names.Contains "seed" then
                        Some "seed"
                    else
                        None

                Ok
                    { Package = Package
                      Path = Path
                      Operation = sprintf "%s.%s" group.Name token
                      Exactness = exactness
                      Members = encoded |> List.map (fst >> declared)
                      Refusals = refusals
                      Seed = seed
                      Document = Document
                      Shape =
                        JObj
                            [ "registry", JStr group.Name
                              "token", JStr token
                              "members", JObj(encoded |> List.map (fun (n, v) -> n, JStr(kindOf v))) ] }
        | _ -> fault [ sprintf "the encoder writes no single token for the case's samples (%A)" tokens ]

    /// This repository's own sources: the dataframe's encoder, decoder and evaluator over the sample
    /// table, and the static walk over the sample schema.
    let sources: PipelineSources =
        { Encode = DataFrameCodec.encodeTransform
          Decode = fun v -> DataFrameCodec.decodeTransform v |> Result.mapError (sprintf "%A")
          Evaluate =
            fun t ->
                DataFrame.evalPipeline [ t ] table
                |> Result.map ignore
                |> Result.mapError (sprintf "%A")
          Walk = SchemaWalk.ofPipeline schema }

    /// Every case of every group, boxed, by group.
    let all: (PipelineGroup * Sampled<obj> list) list =
        let box' (xs: Sampled<'T> list) =
            xs
            |> List.map (fun s ->
                { Case = s.Case
                  Full = s.Full |> List.map box
                  Minimal = box s.Minimal })

        [ PipelineGroup.Transform, box' transforms
          PipelineGroup.AggFn, box' aggFns
          PipelineGroup.WindowFn, box' windowFns
          PipelineGroup.ScalarFn, box' scalarFns
          PipelineGroup.FitFamily, box' fitFamilies
          PipelineGroup.FitLink, box' fitLinks ]

    /// The CLR type of each group's union, for the roster's census.
    let unionOf (group: PipelineGroup) : Type =
        match group with
        | PipelineGroup.Transform -> typeof<Transform>
        | PipelineGroup.AggFn -> typeof<AggFn>
        | PipelineGroup.WindowFn -> typeof<WindowFn>
        | PipelineGroup.ScalarFn -> typeof<ScalarFn>
        | PipelineGroup.FitFamily -> typeof<FitFamily>
        | PipelineGroup.FitLink -> typeof<FitLink>

    /// The census: every case of a group's union has exactly one sampled case, and every sampled case
    /// names a case of the union. `(group, case, what)` for each one that does not.
    let census (cases: (PipelineGroup * Sampled<obj> list) list) : (string * string * string) list =
        [ for group, sampled in cases do
              let union =
                  FSharpType.GetUnionCases(unionOf group, true) |> Array.map _.Name |> Set.ofArray

              let named = sampled |> List.map _.Case

              for c in union do
                  match named |> List.filter ((=) c) |> List.length with
                  | 0 -> yield group.Name, c, "has no declaration, so no card"
                  | 1 -> ()
                  | n -> yield group.Name, c, sprintf "is declared %d times" n

              for c in named |> List.distinct do
                  if not (union.Contains c) then
                      yield group.Name, c, "is declared and is no case of the union" ]

    /// The refusal names the evaluator answers: the cases of `EvalError`, in declaration order.
    let evalErrors: string list =
        FSharpType.GetUnionCases(typeof<EvalError>, true)
        |> Array.map _.Name
        |> List.ofArray
