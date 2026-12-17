namespace Fuaran.Compute

// ============================================================================
//  The derivation of the pipeline's method cards (Phase 623, docs/decisions/D0623.1.md): one card
//  per case of `Transform`, `AggFn`, `WindowFn`, `ScalarFn`, `FitFamily` and `FitLink`, derived through
//  Fuaran.Compute.Describe's roster law from the declarations (PipelineDeclarations) and the texts
//  (PipelineTexts). Each worked example is a law vector of this repository's conformance corpus, read
//  from the extract this package embeds (PipelineExamples.json, written by the suite's `--emit-laws`).
// ============================================================================

open System
open System.IO
open Fuaran.Core
open Fuaran.Compute.Describe

/// The derivation of the pipeline cards from their inputs, apart from the published cards so the suite
/// (and the emission of the examples extract) can derive from changed inputs without the package's own
/// cards being derived first.
module internal PipelineDerivation =

    /// The embedded extract of the law vectors the cards' examples are drawn from.
    [<Literal>]
    let internal ExamplesResource =
        "Fuaran.Compute.DataFrame.Describe.PipelineExamples.json"

    /// The text of the embedded extract.
    let internal examplesText: Lazy<string> =
        lazy
            (let assembly = typeof<CardText>.Assembly

             use stream = assembly.GetManifestResourceStream ExamplesResource

             if isNull stream then
                 failwithf "%s does not embed %s" assembly.FullName ExamplesResource

             use reader = new StreamReader(stream)
             reader.ReadToEnd())

    let private memberOf (name: string) (v: JVal) =
        match v with
        | JObj ms -> ms |> List.tryFind (fst >> (=) name) |> Option.map snd
        | JStr _
        | JInt _
        | JBool _
        | JFloat _
        | JArr _ -> None

    /// The extract read: each vector's id, its call (the pipeline and its source) and its answer.
    let internal parseExamples (text: string) : Result<Map<string, JVal * string>, string> =
        match Json.read ReadOptions.strict text with
        | Error e -> Error(sprintf "the examples extract does not read: %A" e)
        | Ok doc ->
            match memberOf "vectors" doc with
            | Some(JArr vs) ->
                vs
                |> List.map (fun v ->
                    match memberOf "id" v, memberOf "call" v, memberOf "result" v with
                    | Some(JStr id), Some call, Some(JStr result) -> Ok(id, (call, result))
                    | _ -> Error "an example of the extract has no id, call or result")
                |> List.fold
                    (fun acc r ->
                        match acc, r with
                        | Ok xs, Ok x -> Ok(x :: xs)
                        | Error e, _
                        | _, Error e -> Error e)
                    (Ok [])
                |> Result.map Map.ofList
            | Some _
            | None -> Error "the examples extract has no vectors"

    /// The refusal names a declaration states: the evaluator's, less any no card can name (the format's
    /// own, such as `UnknownColumn`, which a card's validator answers before the call), as
    /// Fuaran.Compute.Describe's derivation itself refuses them.
    let internal refusals: Lazy<string list> =
        lazy
            (PipelineDeclarations.evalErrors
             |> List.filter (fun name ->
                 let probe: Declaration =
                     { Package = PipelineDeclarations.Package
                       Path = PipelineDeclarations.Path
                       Operation = "Transform.probe"
                       Exactness = Exactness.Pinned
                       Members = []
                       Refusals = [ name ]
                       Seed = None
                       Document = PipelineDeclarations.Document
                       Shape = JObj [ "probe", JStr name ] }

                 match Derive.declared probe (Author.card "Transform.probe" "A probe." "Which name?") with
                 | Ok _ -> true
                 | Error _ -> false))

    /// Whether the evaluator fits a family under a link, read by fitting the sample table: a pair it
    /// refuses by name is `UnsupportedFit`, and every other answer (a fit, or a refusal of the sample's
    /// rows) is an admitted pair.
    let private admitted (family: FitFamily) (link: FitLink) : bool =
        let spec: FitSpec =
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

        match DataFrame.evalPipeline [ Fit spec ] PipelineDeclarations.table with
        | Error(UnsupportedFit _) -> false
        | Ok _
        | Error _ -> true

    let private token (encode: Transform -> JVal) (member': string) (step: Transform) =
        match memberOf member' (encode step) with
        | Some(JStr t) -> t
        | _ -> "?"

    let private fitOf family link =
        Fit
            { Response = "y"
              Predictors = []
              Intercept = true
              GroupBy = []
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

    /// The line a family's or a link's card carries naming the pairs the evaluator fits, derived by
    /// fitting every pair; none for any other card.
    let internal pairLine (operation: string) : string option =
        let families = PipelineDeclarations.fitFamilies |> List.map _.Minimal
        let links = PipelineDeclarations.fitLinks |> List.map _.Minimal
        let encode = DataFrameCodec.encodeTransform

        let familyToken f =
            token encode "family" (fitOf f FitLink.Identity)

        let linkToken l =
            token encode "link" (fitOf FitFamily.Gaussian l)

        match operation.Split '.' with
        | [| "FitFamily"; t |] ->
            families
            |> List.tryFind (fun f -> familyToken f = t)
            |> Option.map (fun f ->
                let ok = links |> List.filter (admitted f) |> List.map linkToken

                sprintf
                    "Under a link other than %s: the evaluator refuses any other pair by name (UnsupportedFit)."
                    (String.concat ", " ok))
        | [| "FitLink"; t |] ->
            links
            |> List.tryFind (fun l -> linkToken l = t)
            |> Option.map (fun l ->
                let ok = families |> List.filter (fun f -> admitted f l) |> List.map familyToken

                sprintf
                    "Under a family other than %s: the evaluator refuses any other pair by name (UnsupportedFit)."
                    (String.concat ", " ok))
        | _ -> None

    /// One text resolved into the author's part of a card: its examples read from the extract, the
    /// derived line of a family or a link appended to where it does not apply, and the derived answer
    /// types of a function (`PipelineTyping`) appended to its reading rules. Every example the extract
    /// does not hold is a reason.
    let internal authored
        (examples: Map<string, JVal * string>)
        (typing: Map<string, string>)
        (text: CardText)
        : Result<Authored, string list> =
        let missing =
            text.Examples
            |> List.filter (fun e -> not (examples.ContainsKey e.Vector))
            |> List.map (fun e ->
                sprintf
                    "%s names the example vector `%s`, which the extract does not hold"
                    text.Authored.Operation
                    e.Vector)

        if not missing.IsEmpty then
            Error missing
        else
            let a = text.Authored

            Ok
                { a with
                    Applicability =
                        { a.Applicability with
                            DoesNotApply = a.Applicability.DoesNotApply @ Option.toList (pairLine a.Operation) }
                    Interpretation =
                        { a.Interpretation with
                            Rules = a.Interpretation.Rules @ Option.toList (typing.TryFind a.Operation) }
                    Examples =
                        text.Examples
                        |> List.map (fun e ->
                            let call, result = examples.[e.Vector]

                            { Vector = e.Vector
                              Example =
                                { Title = e.Title
                                  Call = call
                                  Result = result
                                  Explanation = e.Explanation } }) }

    /// Everything one derivation reads, so the suite can change any part and watch the cards move.
    type internal Inputs =
        {
            Sources: PipelineSources
            Cases: (PipelineGroup * Sampled<obj> list) list
            Texts: CardText list
            Examples: string
            /// The answer types of every function, by operation, as `PipelineTyping` reads them.
            Typing: Lazy<Map<string, string>>
        }

    /// The answer types of every function of this package's texts, read from the dataframe's evaluator.
    let internal typing: Lazy<Map<string, string>> =
        lazy
            (PipelineTyping.lines DataFrame.evalPipeline (PipelineTexts.all |> List.map (fun t -> t.Authored.Operation)))

    /// This package's own inputs.
    let internal inputs () : Inputs =
        { Sources = PipelineDeclarations.sources
          Cases = PipelineDeclarations.all
          Texts = PipelineTexts.all
          Examples = examplesText.Value
          Typing = typing }

    /// What one derivation answers: the census's findings, the declarations' findings, the texts'
    /// findings, and the roster law's set (the declarations published, the texts authored).
    type internal Derivation =
        { Census: (string * string * string) list
          Undeclared: Finding list
          Unwritten: string list
          Roster: (Published * Authored list) list }

    /// Derive the roster from its inputs.
    let internal derivation (inputs: Inputs) : Derivation =
        let declared =
            [ for group, sampled in inputs.Cases do
                  for s in sampled do
                      yield PipelineDeclarations.declare inputs.Sources group s refusals.Value ]

        let examples, exampleFault =
            match parseExamples inputs.Examples with
            | Ok m -> m, []
            | Error e -> Map.empty, [ e ]

        let texts = inputs.Texts |> List.map (authored examples inputs.Typing.Value)

        { Census = PipelineDeclarations.census inputs.Cases
          Undeclared =
            declared
            |> List.choose (function
                | Error f -> Some f
                | Ok _ -> None)
          Unwritten =
            exampleFault
            @ (texts
               |> List.collect (function
                   | Error e -> e
                   | Ok _ -> []))
          Roster =
            [ Published.Declared(
                  PipelineDeclarations.Package,
                  declared
                  |> List.choose (function
                      | Ok d -> Some d
                      | Error _ -> None)
              ),
              texts
              |> List.choose (function
                  | Ok a -> Some a
                  | Error _ -> None) ] }

    /// Every finding of a derivation, each a line: the census, a case that declares nothing, a text that
    /// cannot be resolved, and the roster law's own findings.
    let internal findings (d: Derivation) : string list =
        [ for group, case, what in d.Census do
              yield sprintf "%s.%s %s" group case what
          for f in d.Undeclared do
              yield sprintf "%s.%s derives no declaration: %s" f.Group f.Case (String.concat "; " f.Reasons)
          yield! d.Unwritten
          for f in Roster.findingsOf d.Roster do
              yield Roster.describe f ]
