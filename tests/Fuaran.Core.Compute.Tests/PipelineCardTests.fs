module Fuaran.Compute.Tests.PipelineCardTests

// ---------------------------------------------------------------------------
// Phase 623 (D623.1): a method card for every member of the dataframe pipeline.
//
// What this file holds, and why each property is there:
//
//   1. The cards meet the published format as DATA: every card validates against the pinned copy of
//      the method-card/v1 schemas (`conformance/cards/method-card-v1/`, each file held to `pin.json`),
//      a malformed card is refused, and every card keeps the format's §12.1 rules (`CardRules`).
//   2. The roster law, every way it can fail: every case of the six unions has exactly one card and
//      every card names a case; a missing card, a repeated card, a card naming no member and two
//      cards deriving one id each go red.
//   3. Identity, exactness and signature are DERIVED: a changed encoder, decoder, evaluator or static
//      walk moves the declarations, and a text claiming a refusal the declaration lacks is refused.
//   4. The committed card document and the examples extract are what the derivation writes now
//      (`--emit-laws` writes both), and every example is a law vector of `conformance/laws`, bit for bit.
//   5. The members, registries and admitted fit pairs agree with the pipeline wire specification.
//   6. Every claim a card's text makes is checked against the evaluator as it runs: seeded random
//      inputs against a reference for the aggregate, window and scalar functions, and the extremes
//      and the bounds each card states, measured from both sides.
// ---------------------------------------------------------------------------

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open Microsoft.FSharp.Reflection
open Fuaran.Core
open Fuaran.Compute

// ── shared ─────────────────────────────────────────────────────────────────────────────────────────

let private schemaDir () =
    Path.Combine(OwnedConformance.root (), "cards", "method-card-v1")

let private family = lazy (CardSchema.load (schemaDir ()))

let private sha256 (bytes: byte[]) =
    Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

let private cardOf (id: string) : Describe.MethodCard =
    match PipelineCards.card id with
    | Some c -> c
    | None -> failtestf "no pipeline card has the id %s" id

let private own () =
    PipelineDerivation.derivation (PipelineDerivation.inputs ())

let private declarations (d: PipelineDerivation.Derivation) : Describe.Declaration list =
    d.Roster
    |> List.collect (fun (p, _) ->
        match p with
        | Describe.Published.Declared(_, ds) -> ds
        | Describe.Published.Compiled _ -> [])

let private sampledOf (group: PipelineGroup) (case: string) : Sampled<obj> =
    PipelineDeclarations.all
    |> List.find (fst >> (=) group)
    |> snd
    |> List.find (fun s -> s.Case = case)

let private declareWith (src: PipelineSources) (group: PipelineGroup) (case: string) =
    PipelineDeclarations.declare src group (sampledOf group case) PipelineDerivation.refusals.Value

let private memberNamed (name: string) (d: Describe.Declaration) =
    d.Members |> List.find (fun m -> m.Name = name)

let private parameter (card: Describe.MethodCard) (name: string) : Describe.Parameter =
    match card.Signature.Parameters |> List.tryFind (fun p -> p.Name = name) with
    | Some p -> p
    | None -> failtestf "%s has no parameter %s" card.Identity.Id name

// ── evaluation ─────────────────────────────────────────────────────────────────────────────────────

let private table (cols: (string * ColumnType * Cell list) list) : Table =
    { Schema = cols |> List.map (fun (n, t, _) -> Field.create n t)
      Columns =
        cols
        |> List.map (fun (n, t, cs) ->
            match Column.ofCells n t cs with
            | Ok c -> c
            | Error e -> failwithf "%A" e) }

let private eval (steps: Transform list) (t: Table) = DataFrame.evalPipeline steps t

let private ok (r: Result<Table, EvalError>) : Table =
    match r with
    | Ok t -> t
    | Error e -> failtestf "the evaluator refused: %A" e

let private cells (name: string) (t: Table) : Cell list =
    match t.Schema |> List.tryFindIndex (fun f -> f.Name = name) with
    | Some i -> Column.toCells t.Columns.[i]
    | None -> failtestf "no column %s in %A" name (t.Schema |> List.map _.Name)

let private typeOf (name: string) (t: Table) : ColumnType =
    (t.Schema |> List.find (fun f -> f.Name = name)).Type

let private caseOf (e: EvalError) =
    (fst (FSharpValue.GetUnionFields(e, typeof<EvalError>))).Name

/// The refusal a step answers: its case name, or `ok`; an exception the evaluator raises is `thrown`.
let private verdict (steps: Transform list) (t: Table) : string =
    try
        match eval steps t with
        | Ok _ -> "ok"
        | Error e -> caseOf e
    with _ ->
        "thrown"

let private expectVerdict (expected: string) (steps: Transform list) (t: Table) (what: string) =
    Expect.equal (verdict steps t) expected what

let private agg fn o =
    { Name = "r"
      Fn = fn
      Of = o
      Weight = None }

let private wagg fn o w = { agg fn o with Weight = Some w }

let private derive (e: ColExpr) = Transform.Derive("z", e)

let private one = table [ "u", IntType, [ Int 0 ] ]

/// The value of a scalar expression over a one-row table.
let private scalarOf (e: ColExpr) : Result<Cell * ColumnType, string> =
    try
        match eval [ derive e ] one with
        | Ok t -> Ok((cells "z" t).Head, typeOf "z" t)
        | Error e -> Error(caseOf e)
    with _ ->
        Error "thrown"

let private fn (f: ScalarFn) (args: ColExpr list) = ApplyFn(f, args)

let private flt (c: Cell) : float =
    match c with
    | Float f -> f
    | Int i -> float i
    | other -> failtestf "not a number: %A" other

let private close (a: float) (b: float) =
    (Double.IsNaN a && Double.IsNaN b)
    || a = b
    || abs (a - b) <= 1e-12 * max 1.0 (max (abs a) (abs b))

// ── the format ─────────────────────────────────────────────────────────────────────────────────────

let private formatTests =
    testList
        "the format"
        [ testCase
              "the pinned schemas are the published files, byte for byte, and use only keywords the validator implements"
          <| fun () ->
              use pin =
                  JsonDocument.Parse(File.ReadAllText(Path.Combine(schemaDir (), "pin.json")))

              Expect.equal (pin.RootElement.GetProperty("tag").GetString()) "v0.3.0" "the pinned tag"

              let pinned =
                  [ for f in pin.RootElement.GetProperty("files").EnumerateArray() ->
                        f.GetProperty("file").GetString(), f.GetProperty("sha256").GetString() ]

              let present =
                  Directory.GetFiles(schemaDir (), "*.schema.json")
                  |> Array.map Path.GetFileName
                  |> Set.ofArray

              Expect.equal
                  (pinned |> List.map fst |> Set.ofList)
                  present
                  "pin.json names exactly the schema files present"

              for file, digest in pinned do
                  Expect.equal
                      (sha256 (File.ReadAllBytes(Path.Combine(schemaDir (), file))))
                      digest
                      (sprintf
                          "%s is not the file pin.json records: re-pin from the format's tag, never edit the copy"
                          file)

              for KeyValue(file, doc) in family.Value.Docs do
                  let outside = Set.difference (CardSchema.keywords doc) CardSchema.supported
                  Expect.isEmpty outside (sprintf "%s uses keywords the validator does not implement" file)

          testCase "every pipeline card validates against the pinned card schema"
          <| fun () ->
              for c in PipelineCards.cards do
                  Expect.isEmpty
                      (CardSchema.validate family.Value "card.schema.json" (Describe.MethodCard.toWire c))
                      (sprintf "%s does not validate" c.Identity.Id)

          testCase "a malformed card is refused"
          <| fun () ->
              let text = Describe.MethodCard.toWire PipelineCards.cards.Head
              let broken = text.Replace("\"method-card/v1\"", "\"method-card/v0\"")
              Expect.notEqual broken text "the family was replaced"
              Expect.isNonEmpty (CardSchema.validate family.Value "card.schema.json" broken) "a wrong family is refused"

              let noId = text.Replace("\"id\":", "\"ident\":")

              Expect.isNonEmpty
                  (CardSchema.validate family.Value "card.schema.json" noId)
                  "a card with no id is refused"

          testCase "every pipeline card keeps the format's rules a schema cannot state"
          <| fun () ->
              Expect.isEmpty (PipelineCards.cards |> List.collect CardRules.rules) "the §12.1 rules"
              Expect.isEmpty (CardRules.unresolvedAlternatives PipelineCards.cards) "every alternative is a card"

          testCase "the rules go red on each breach"
          <| fun () ->
              let c = cardOf "compute.transform.limit"

              let say s =
                  { c with
                      Interpretation = { c.Interpretation with Say = [ s ] } }

              Expect.isNonEmpty (CardRules.rules (say "keeps {rows} rows")) "a slot naming no argument"
              Expect.isNonEmpty (CardRules.rules (say "keeps {n} rows of 10")) "a figure outside a slot"

              let reserved =
                  { c with
                      Signature =
                          { c.Signature with
                              Refusals =
                                  [ { Name = "UnknownColumn"
                                      Statement = "s"
                                      Remedy = "r"
                                      Check = None } ] } }

              Expect.isNonEmpty (CardRules.rules reserved) "a reserved condition name"

              let unseeded =
                  { c with
                      Identity =
                          { c.Identity with
                              Determinism = Describe.Determinism.SeededReplayable } }

              Expect.isNonEmpty (CardRules.rules unseeded) "a seeded card with no seed"

              let alt =
                  { c with
                      Applicability =
                          { c.Applicability with
                              Alternatives =
                                  [ { Method = "compute.transform.nope"
                                      PreferWhen = "never" } ] } }

              Expect.isNonEmpty
                  (CardRules.unresolvedAlternatives (alt :: PipelineCards.cards))
                  "an alternative naming no card" ]

// ── the roster law ─────────────────────────────────────────────────────────────────────────────────

let private unions =
    [ typeof<Transform>
      typeof<AggFn>
      typeof<WindowFn>
      typeof<ScalarFn>
      typeof<FitFamily>
      typeof<FitLink> ]

let private textOf (operation: string) =
    PipelineTexts.all |> List.find (fun t -> t.Authored.Operation = operation)

let private findingsWith (texts: CardText list) =
    PipelineDerivation.findings (
        PipelineDerivation.derivation
            { PipelineDerivation.inputs () with
                Texts = texts }
    )

let private rosterTests =
    testList
        "the roster law"
        [ testCase "every member of the six unions has exactly one card, and every card names a member"
          <| fun () ->
              Expect.isEmpty (PipelineDerivation.findings (own ())) "the derivation's findings"

              let expected =
                  unions |> List.sumBy (fun t -> FSharpType.GetUnionCases(t, true).Length)

              Expect.equal PipelineCards.cards.Length expected "one card per union case"
              Expect.equal expected 84 "the census this phase was written against"

              let ids = PipelineCards.cards |> List.map _.Identity.Id
              Expect.equal (List.distinct ids) ids "no id is shared"

              Expect.equal
                  (cardOf "compute.transform.group-by").Signature.ToolName
                  "compute_transform_group_by"
                  "an id and its tool name"

              Expect.isSome (PipelineCards.card "compute.fit-link.inverse-square") "a kebab-cased id"
              Expect.isNone (PipelineCards.card "compute.transform.nope") "no card for no member"

          testCase "the law goes red on a member with no card"
          <| fun () ->
              let fs =
                  findingsWith (
                      PipelineTexts.all
                      |> List.filter (fun t -> t.Authored.Operation <> "Transform.groupBy")
                  )

              Expect.contains
                  fs
                  "Fuaran.Compute.DataFrame.Describe publishes `Transform.groupBy` and no card describes it"
                  "uncarded"

          testCase "the law goes red on a repeated card"
          <| fun () ->
              let fs = findingsWith (PipelineTexts.all @ [ textOf "AggFn.sum" ])
              Expect.contains fs "Fuaran.Compute.DataFrame.Describe's `AggFn.sum` has more than one card" "repeated"

          testCase "the law goes red on a card naming no member"
          <| fun () ->
              let t = textOf "Transform.distinct"

              let stray =
                  { t with
                      Authored =
                          { t.Authored with
                              Operation = "Transform.dedupe" } }

              let fs = findingsWith (PipelineTexts.all @ [ stray ])

              Expect.contains
                  fs
                  "a card names `Transform.dedupe`, which Fuaran.Compute.DataFrame.Describe does not publish"
                  "unpublished"

          testCase "the law goes red on two cards that derive one id"
          <| fun () ->
              let d = own ()
              let filter = declarations d |> List.find (fun x -> x.Operation = "Transform.filter")
              let text = (textOf "Transform.filter").Authored

              let fs =
                  Describe.Roster.findingsOf (
                      d.Roster
                      @ [ Describe.Published.Declared(
                              "Fuaran.Compute.Other",
                              [ { filter with
                                    Package = "Fuaran.Compute.Other" } ]
                          ),
                          [ text ] ]
                  )

              Expect.contains fs (Describe.RosterFinding.SharedId "compute.transform.filter") "a shared id"

          testCase "the census goes red on a case with no declaration, a repeated one and a stray one"
          <| fun () ->
              let drop =
                  PipelineDeclarations.all
                  |> List.map (fun (g, xs) -> g, (if g = PipelineGroup.WindowFn then xs.Tail else xs))

              Expect.contains
                  (PipelineDeclarations.census drop)
                  ("WindowFn", "RowNumber", "has no declaration, so no card")
                  "a missing case"

              let twice =
                  PipelineDeclarations.all
                  |> List.map (fun (g, xs) -> g, (if g = PipelineGroup.FitLink then xs @ [ xs.Head ] else xs))

              Expect.contains
                  (PipelineDeclarations.census twice)
                  ("FitLink", "Identity", "is declared 2 times")
                  "a repeated case"

              let stray =
                  PipelineDeclarations.all
                  |> List.map (fun (g, xs) ->
                      g,
                      (if g = PipelineGroup.AggFn then
                           xs @ [ { xs.Head with Case = "Mode" } ]
                       else
                           xs))

              Expect.contains
                  (PipelineDeclarations.census stray)
                  ("AggFn", "Mode", "is declared and is no case of the union")
                  "a stray case" ]

// ── the derivation moves with its sources ──────────────────────────────────────────────────────────

let private rename (from': string) (to': string) (v: JVal) =
    match v with
    | JObj ms -> JObj(ms |> List.map (fun (k, x) -> (if k = from' then to' else k), x))
    | other -> other

let private derivationTests =
    let src = PipelineDeclarations.sources

    testList
        "the derivation"
        [ testCase "an encoder that writes another member moves the declaration"
          <| fun () ->
              let changed =
                  { src with
                      Encode =
                          fun t ->
                              match t with
                              | Limit _ -> rename "offset" "skip" (src.Encode t)
                              | _ -> src.Encode t }

              match declareWith changed PipelineGroup.Transform "Limit" with
              | Error f ->
                  Expect.contains
                      f.Reasons
                      "the encoder writes `skip`, which the hand table does not classify"
                      "the new member"

                  Expect.contains
                      f.Reasons
                      "the hand table classifies `offset`, which the encoder never writes for limit"
                      "the old one"
              | Ok _ -> failtest "a renamed member must not declare"

          testCase "a decoder that needs a member makes it required"
          <| fun () ->
              let before =
                  match declareWith src PipelineGroup.Transform "Limit" with
                  | Ok d -> memberNamed "offset" d
                  | Error f -> failtestf "%A" f

              Expect.isFalse before.Required "offset is optional"

              Expect.equal
                  before.Default
                  (Some(Describe.DefaultValue.Integer 0))
                  "its default is what the encoder writes"

              let changed =
                  { src with
                      Decode =
                          fun v ->
                              match v with
                              | JObj ms when
                                  ms |> List.contains ("$type", JStr "limit")
                                  && not (ms |> List.exists (fst >> (=) "offset"))
                                  ->
                                  Error "offset is required"
                              | _ -> src.Decode v }

              match declareWith changed PipelineGroup.Transform "Limit" with
              | Ok d ->
                  Expect.isTrue (memberNamed "offset" d).Required "offset moved to required"
                  Expect.isNone (memberNamed "offset" d).Default "a required member has no default"
              | Error f -> failtestf "%A" f

          testCase "an evaluator that admits a missing weight makes it optional"
          <| fun () ->
              let weightOf (s: PipelineSources) =
                  match declareWith s PipelineGroup.AggFn "WeightedMean" with
                  | Ok d -> (memberNamed "weight" d).Required
                  | Error f -> failtestf "%A" f

              Expect.isTrue (weightOf src) "the evaluator refuses a weighted aggregate with no weight"

              Expect.isFalse
                  (weightOf { src with Evaluate = fun _ -> Ok() })
                  "an evaluator that admits it moves the card"

          testCase "a static walk that marks a column host-rounded moves the exactness and the hash"
          <| fun () ->
              let mark (k: SchemaKnowledge) =
                  let r (cs: ColumnKnowledge list) =
                      cs
                      |> List.map (fun c ->
                          { c with
                              Exactness = Exactness.HostRounded })

                  match k with
                  | SchemaKnowledge.Closed cs -> SchemaKnowledge.Closed(r cs)
                  | SchemaKnowledge.AtLeast(cs, why) -> SchemaKnowledge.AtLeast(r cs, why)

              let changed = { src with Walk = src.Walk >> mark }

              match
                  declareWith src PipelineGroup.Transform "Filter", declareWith changed PipelineGroup.Transform "Filter"
              with
              | Ok a, Ok b ->
                  Expect.equal a.Exactness Describe.Exactness.Pinned "the walk's class"
                  Expect.equal b.Exactness Describe.Exactness.HostRounded "the moved class"

                  let card (d: Describe.Declaration) =
                      match Describe.Derive.declared d (textOf "Transform.filter").Authored with
                      | Ok c -> c
                      | Error e -> failtestf "%A" e

                  Expect.notEqual (card a).Identity.DefinitionHash (card b).Identity.DefinitionHash "the hash moved"
                  Expect.equal (card b).Identity.Determinism Describe.Determinism.HostRounded "the determinism moved"
              | a, b -> failtestf "%A %A" a b

          testCase "every card's exactness is the static walk's"
          <| fun () ->
              for d in declarations (own ()) do
                  Expect.equal
                      d.Exactness
                      Describe.Exactness.Pinned
                      (sprintf "%s: the walk reaches only pinned columns" d.Operation)

          testCase "a text that claims a refusal its declaration lacks is refused"
          <| fun () ->
              let t = textOf "Transform.filter"

              let claimed =
                  { t with
                      Authored =
                          { t.Authored with
                              Refusals = t.Authored.Refusals @ [ Describe.Author.refusal "DiskFull" "s" "r" ] } }

              let fs =
                  findingsWith (PipelineTexts.all |> List.map (fun x -> if x = t then claimed else x))

              Expect.exists fs (fun f -> f.Contains "Transform.filter" && f.Contains "DiskFull") "the refusal is named"

          testCase "the refusals a card can name are the evaluator's, less the format's own"
          <| fun () ->
              Expect.equal
                  PipelineDerivation.refusals.Value
                  (PipelineDeclarations.evalErrors |> List.filter ((<>) "UnknownColumn"))
                  "UnknownColumn is the format's, answered before the call"

          testCase "a seeded step's seed is a required integer and its determinism seeded"
          <| fun () ->
              for id in [ "compute.transform.kmeans"; "compute.transform.bootstrap" ] do
                  let c = cardOf id
                  Expect.equal c.Signature.Seed (Some "seed") (id + " names its seed")
                  Expect.equal c.Identity.Determinism Describe.Determinism.SeededReplayable (id + " replays")
                  Expect.isTrue (parameter c "seed").Required (id + " requires it")

              Expect.isEmpty
                  (PipelineCards.cards
                   |> List.filter (fun c ->
                       c.Identity.Determinism <> Describe.Determinism.Pinned && c.Signature.Seed.IsNone))
                  "every other card is pinned" ]

// ── emission and examples ──────────────────────────────────────────────────────────────────────────

let private emitHint =
    "regenerate with: dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-laws"

let private identities (document: string) : Map<string, string * string> =
    use doc = JsonDocument.Parse document

    [ for c in doc.RootElement.GetProperty("cards").EnumerateArray() ->
          let i = c.GetProperty "identity"

          i.GetProperty("id").GetString(),
          (i.GetProperty("version").GetString(), i.GetProperty("definitionHash").GetString()) ]
    |> Map.ofList

/// The cards whose definition moved while their version did not: a definition is a contract.
let private unversioned (committed: string) (cards: Describe.MethodCard list) : string list =
    let before = identities committed

    [ for c in cards do
          match before.TryFind c.Identity.Id with
          | Some(v, h) when h <> c.Identity.DefinitionHash && v = c.Identity.Version ->
              yield sprintf "%s: its definition moved and its version %s did not" c.Identity.Id v
          | _ -> () ]

let private uncovered =
    [ "compute.window-fn.competition-rank"
      "compute.window-fn.ntile"
      "compute.window-fn.cumul-min"
      "compute.scalar-fn.trim"
      "compute.scalar-fn.replace"
      "compute.scalar-fn.date-diff-days"
      "compute.scalar-fn.index-of"
      "compute.scalar-fn.date-trunc" ]

let private emissionTests =
    testList
        "emission"
        [ testCase "the committed card document is the bytes the cards write"
          <| fun () ->
              let path = PipelineCardExport.cardsPath ()
              Expect.isTrue (File.Exists path) (sprintf "%s is missing: %s" path emitHint)

              Expect.equal
                  (File.ReadAllText path)
                  PipelineCards.document
                  (sprintf "the card document is stale: %s" emitHint)

          testCase "the embedded examples extract is the extract of this checkout's law vectors"
          <| fun () ->
              let path = PipelineCardExport.examplesPath ()
              let text = PipelineCardExport.examplesText ()
              Expect.equal (File.ReadAllText path) text (sprintf "the extract is stale: %s" emitHint)
              Expect.equal PipelineDerivation.examplesText.Value text "the package embeds the committed extract"

          testCase "the version rule goes red on a definition that moved under the same version"
          <| fun () ->
              Expect.isEmpty
                  (unversioned (File.ReadAllText(PipelineCardExport.cardsPath ())) PipelineCards.cards)
                  "no card moved"

              let c = cardOf "compute.transform.limit"

              let moved =
                  { c with
                      Identity =
                          { c.Identity with
                              DefinitionHash = "sha256:" + String('0', 64) } }

              Expect.isNonEmpty (unversioned PipelineCards.document [ moved ]) "a moved definition under one version"

          testCase "every worked example is a law vector, bit for bit"
          <| fun () ->
              let vectors = PipelineCardExport.vectors ()

              for t in PipelineTexts.all do
                  let c =
                      PipelineCards.cards
                      |> List.find (fun c ->
                          c.Identity.Id = Describe.Derive.id PipelineDeclarations.Path t.Authored.Operation)

                  Expect.equal c.Examples.Length t.Examples.Length (c.Identity.Id + ": one example per named vector")

                  for e, w in List.zip c.Examples t.Examples do
                      match vectors.TryFind w.Vector with
                      | Some(call, result) ->
                          Expect.equal e.Call call (sprintf "%s: the call is the vector %s's" c.Identity.Id w.Vector)

                          Expect.equal
                              e.Result
                              result
                              (sprintf "%s: the answer is the vector %s's" c.Identity.Id w.Vector)
                      | None -> failtestf "%s names %s, which conformance/laws does not hold" c.Identity.Id w.Vector

          testCase "the cards no law vector covers carry no example, and are named"
          <| fun () ->
              let none =
                  PipelineCards.cards
                  |> List.filter (fun c -> c.Examples.IsEmpty)
                  |> List.map _.Identity.Id

              Expect.equal (List.sort none) (List.sort uncovered) "the members with no covering vector" ]

// ── the pipeline wire specification ────────────────────────────────────────────────────────────────

let private specText () =
    match PipelineSpecCorpus.resolve () with
    | Ok root -> File.ReadAllText(Path.Combine(root, "PIPELINE_WIRE.md"))
    | Error e -> failtestf "the pipeline wire specification is not resolved: %s" e

let private ticked = Regex(@"`([A-Za-z0-9]+)`", RegexOptions.Compiled)

let private section (text: string) (start: string) (stop: string) =
    let i = text.IndexOf start
    let j = text.IndexOf(stop, i + 1)
    text.Substring(i, j - i)

let private tokensOf (cards: Describe.MethodCard list) (group: string) =
    cards
    |> List.choose (fun c ->
        let prefix = "compute." + group + "."
        if c.Identity.Id.StartsWith prefix then Some c else None)
    |> List.length

let private specTests =
    testList
        "the pipeline specification"
        [ testCase "every step's members are the members §5.1 states"
          <| fun () ->
              let text = specText ()
              let steps = section text "### 5.1 Steps" "**The fit members**"
              let fitMembers = section text "**The fit members**" "### 5.2"

              let rows (s: string) =
                  s.Split('\n')
                  |> Array.filter (fun l -> l.StartsWith "| `" && not (l.StartsWith "| `$type`"))
                  |> Array.map (fun l -> l.Replace("\\|", "/").Split('|') |> Array.map _.Trim())

              let fit = rows fitMembers |> Array.map (fun r -> r.[1].Trim('`')) |> Set.ofArray

              let spec =
                  rows steps
                  |> Array.map (fun r ->
                      let token = r.[1].Trim('`')

                      let members =
                          if token = "fit" then
                              fit
                          else
                              Regex.Matches(r.[2], @"`([A-Za-z]+)`:")
                              |> Seq.map _.Groups.[1].Value
                              |> Set.ofSeq

                      token, members)
                  |> Map.ofArray

              let declared =
                  declarations (own ())
                  |> List.filter (fun d -> d.Operation.StartsWith "Transform.")
                  |> List.map (fun d -> d.Operation.Substring 10, d.Members |> List.map _.Name |> Set.ofList)
                  |> Map.ofList

              Expect.equal
                  (declared |> Map.keys |> List.ofSeq |> List.sort)
                  (spec |> Map.keys |> List.ofSeq |> List.sort)
                  "the step kinds"

              for KeyValue(token, members) in spec do
                  Expect.equal (Set.toList declared.[token]) (Set.toList members) (sprintf "the members of %s" token)

          testCase "every registry's tokens are the cards' operations"
          <| fun () ->
              let text = specText ()
              let registries = section text "### 5.3 Registries" "**Admitted family"

              let row (name: string) =
                  registries.Split('\n')
                  |> Array.find (fun l -> l.StartsWith("| " + name + " "))
                  |> fun l -> l.Split('|').[2]
                  |> ticked.Matches
                  |> Seq.map _.Groups.[1].Value
                  |> Set.ofSeq

              let operations (group: string) =
                  PipelineCards.cards
                  |> List.choose (fun c ->
                      let op =
                          (PipelineTexts.all
                           |> List.find (fun t ->
                               Describe.Derive.id PipelineDeclarations.Path t.Authored.Operation = c.Identity.Id))
                              .Authored.Operation

                      if op.StartsWith(group + ".") then
                          Some(op.Substring(group.Length + 1))
                      else
                          None)
                  |> Set.ofList

              for registry, group in
                  [ "step kind", "Transform"
                    "aggregate", "AggFn"
                    "window function", "WindowFn"
                    "scalar function", "ScalarFn"
                    "fit family", "FitFamily"
                    "fit link", "FitLink" ] do
                  Expect.equal (operations group) (row registry) (sprintf "the %s registry" registry)

          testCase "every family's and link's card names the admitted pairs the specification states"
          <| fun () ->
              let text = specText ()
              let i = text.IndexOf "**Admitted family and link pairs.**"
              let paragraph = text.Substring(i, text.IndexOf("Any other pair", i) - i)

              let pairs =
                  paragraph.Substring(paragraph.IndexOf "`").Split(';')
                  |> Array.collect (fun part ->
                      let w = Regex.Match(part, @"\swith\s").Index
                      let fams = ticked.Matches(part.Substring(0, w)) |> Seq.map _.Groups.[1].Value
                      let links = ticked.Matches(part.Substring w) |> Seq.map _.Groups.[1].Value

                      [| for f in fams do
                             for l in links -> f, l |])
                  |> Set.ofArray

              Expect.equal pairs.Count 26 "the specification's pairs"

              let line (id: string) =
                  (cardOf id).Applicability.DoesNotApply |> List.last

              let named (s: string) =
                  let head = s.Substring(0, s.IndexOf ':')

                  Regex.Matches(head, @"(?:than |, )([A-Za-z]+)")
                  |> Seq.map _.Groups.[1].Value
                  |> Set.ofSeq

              for f in pairs |> Set.map fst do
                  let id = Describe.Derive.id PipelineDeclarations.Path ("FitFamily." + f)

                  Expect.equal
                      (named (line id))
                      (pairs |> Set.filter (fst >> (=) f) |> Set.map snd)
                      (id + " names its links")

              for l in pairs |> Set.map snd do
                  let id = Describe.Derive.id PipelineDeclarations.Path ("FitLink." + l)

                  Expect.equal
                      (named (line id))
                      (pairs |> Set.filter (snd >> (=) l) |> Set.map fst)
                      (id + " names its families") ]

// ── the claims: aggregates ─────────────────────────────────────────────────────────────────────────

let private rng (seed: int) = Random(seed)

let private randomFloats (r: Random) (n: int) : Cell list =
    [ for _ in 1..n ->
          match r.Next 10 with
          | 0 -> Null
          | _ -> Float(Math.Round(r.NextDouble() * 200.0 - 100.0, r.Next 4)) ]

let private aggOver (fn: AggFn) (xs: Cell list) (ws: Cell list option) : Cell =
    let cols =
        [ "g", StringType, xs |> List.map (fun _ -> Str "a"); "x", FloatType, xs ]
        @ (ws |> Option.map (fun w -> [ "w", FloatType, w ]) |> Option.defaultValue [])

    let a =
        match ws with
        | Some _ -> wagg fn "x" "w"
        | None -> agg fn "x"

    (cells "r" (ok (eval [ GroupBy([ "g" ], [ a ]) ] (table cols)))).Head

let private presentOf (xs: Cell list) =
    xs
    |> List.choose (function
        | Float f -> Some f
        | _ -> None)

let private aggregateTests =
    testList
        "the aggregate cards' claims"
        [ testCase "over seeded random columns, every aggregate answers what its card says"
          <| fun () ->
              let r = rng 623

              for _ in 1..150 do
                  let n = 1 + r.Next 12
                  let xs = randomFloats r n
                  let v = presentOf xs
                  let at fn = aggOver fn xs None
                  let num c = flt c

                  if v.IsEmpty then
                      for fn in [ AggFn.Sum; AggFn.Mean; AggFn.Min; AggFn.Max; AggFn.Median; AggFn.StdDev ] do
                          Expect.equal (at fn) Null (sprintf "%A of all nulls is null" fn)
                  else
                      Expect.isTrue (close (num (at AggFn.Sum)) (List.sum v)) "sum"
                      Expect.isTrue (close (num (at AggFn.Mean)) (List.average v)) "mean"
                      Expect.equal (num (at AggFn.Min)) (List.min v) "min"
                      Expect.equal (num (at AggFn.Max)) (List.max v) "max"

                      let s = List.sort v
                      let m = s.Length

                      let median =
                          if m % 2 = 1 then
                              s.[m / 2]
                          else
                              (s.[m / 2 - 1] + s.[m / 2]) / 2.0

                      Expect.isTrue (close (num (at AggFn.Median)) median) "median: the mean of the two middle values"

                      let mean = List.average v
                      let pop = sqrt (v |> List.averageBy (fun x -> (x - mean) ** 2.0))

                      Expect.isTrue
                          (abs (num (at AggFn.StdDev) - pop) <= 1e-9 * max 1.0 pop)
                          "stddev divides by the count"

                  Expect.equal (at AggFn.Count) (Int v.Length) "count counts the present values"

                  Expect.equal
                      (at AggFn.CountDistinct)
                      (Int(
                          v
                          |> List.map (fun x -> if x = 0.0 then 0.0 else x)
                          |> List.distinct
                          |> List.length
                      ))
                      "countDistinct"

                  Expect.equal (at AggFn.First) xs.Head "first is the first row's value, null or not"
                  Expect.equal (at AggFn.Last) (List.last xs) "last is the last row's value, null or not"

                  let ws = [ for _ in xs -> Float(float (r.Next 4)) ]

                  let pairs =
                      List.zip xs ws
                      |> List.choose (function
                          | Float x, Float w -> Some(x, w)
                          | _ -> None)

                  let sw = pairs |> List.sumBy snd
                  let wat fn = aggOver fn xs (Some ws)

                  if pairs.IsEmpty || sw = 0.0 then
                      Expect.equal (wat AggFn.WeightedMean) Null "no weight answers null"
                  else
                      let wsum = pairs |> List.sumBy (fun (x, w) -> x * w)
                      let wmean = wsum / sw
                      let wvar = (pairs |> List.sumBy (fun (x, w) -> w * (x - wmean) ** 2.0)) / sw
                      let effn = sw * sw / (pairs |> List.sumBy (fun (_, w) -> w * w))
                      Expect.isTrue (close (num (wat AggFn.WeightedSum)) wsum) "weightedSum"
                      Expect.isTrue (close (num (wat AggFn.WeightedMean)) wmean) "weightedMean"

                      Expect.isTrue
                          (abs (num (wat AggFn.WeightedVariance) - wvar) <= 1e-9 * max 1.0 wvar)
                          "weightedVariance divides by the total weight"

                      Expect.isTrue
                          (close (num (wat AggFn.EffectiveN)) effn)
                          "effectiveN reads only rows whose value is present"

          testCase "the extremes the aggregate cards state"
          <| fun () ->
              let ints xs =
                  table [ "g", StringType, xs |> List.map (fun _ -> Str "a"); "x", IntType, xs ]

              let floats xs =
                  table [ "g", StringType, xs |> List.map (fun _ -> Str "a"); "x", FloatType, xs ]

              let sumOf t =
                  verdict [ GroupBy([ "g" ], [ agg AggFn.Sum "x" ]) ] t

              Expect.equal (sumOf (ints [ Int Int32.MaxValue; Int 0 ])) "ok" "an int32 total at the top fits"
              Expect.equal (sumOf (ints [ Int Int32.MaxValue; Int 1 ])) "OverflowError" "one past it is refused"

              Expect.equal
                  (typeOf "r" (ok (eval [ GroupBy([ "g" ], [ agg AggFn.Sum "x" ]) ] (ints [ Int 1 ]))))
                  IntType
                  "an int sums to an int"

              Expect.equal (sumOf (floats [ Float Double.MaxValue; Float 0.0 ])) "ok" "a float total at the top fits"

              Expect.equal
                  (sumOf (floats [ Float Double.MaxValue; Float Double.MaxValue ]))
                  "OverflowError"
                  "a float total past it is refused"

              let meanOf t =
                  (cells "r" (ok (eval [ GroupBy([ "g" ], [ agg AggFn.Mean "x" ]) ] t))).Head

              Expect.equal
                  (meanOf (floats [ Float 1e308; Float 1e308 ]))
                  (Float 1e308)
                  "a mean does not overflow through its total"

              Expect.isTrue
                  (Double.IsNaN(flt (meanOf (floats [ Float nan; Float 1.0 ]))))
                  "NaN propagates through a mean"

              Expect.equal
                  (aggOver AggFn.Min [ Float nan; Float 4.0 ] None)
                  (Float 4.0)
                  "NaN orders above every number: not the minimum"

              Expect.isTrue (Double.IsNaN(flt (aggOver AggFn.Max [ Float nan; Float 4.0 ] None))) "and the maximum"

              Expect.isTrue
                  (Double.IsNaN(flt (aggOver AggFn.StdDev [ Float infinity; Float 4.0 ] None)))
                  "an infinity's spread is NaN"

              Expect.equal (aggOver AggFn.Count [ Float nan; Null ] None) (Int 1) "NaN is counted, null is not"

              Expect.equal
                  (aggOver AggFn.CountDistinct [ Float 0.0; Float -0.0; Float nan; Null ] None)
                  (Int 2)
                  "zero is one value; NaN a value"

              let strs =
                  table [ "g", StringType, [ Str "a"; Str "a" ]; "x", StringType, [ Str "b"; Str "a" ] ]

              Expect.equal (verdict [ GroupBy([ "g" ], [ agg AggFn.Sum "x" ]) ] strs) "AggError" "a string does not sum"
              Expect.equal (verdict [ GroupBy([ "g" ], [ agg AggFn.Median "x" ]) ] strs) "AggError" "nor has a median"
              Expect.equal (verdict [ GroupBy([ "g" ], [ agg AggFn.Min "x" ]) ] strs) "ok" "but has a minimum"

              let wt w =
                  table
                      [ "g", StringType, [ Str "a"; Str "a" ]
                        "x", FloatType, [ Float 1.0; Float 2.0 ]
                        "w", FloatType, w ]

              Expect.equal
                  (verdict [ GroupBy([ "g" ], [ wagg AggFn.WeightedMean "x" "w" ]) ] (wt [ Float -1.0; Float 2.0 ]))
                  "AggError"
                  "a negative weight"

              Expect.equal
                  (verdict [ GroupBy([ "g" ], [ wagg AggFn.WeightedMean "x" "w" ]) ] (wt [ Float 0.0; Float 2.0 ]))
                  "ok"
                  "a zero weight"

              Expect.equal
                  (verdict [ GroupBy([ "g" ], [ agg AggFn.WeightedMean "x" ]) ] (wt [ Float 1.0; Float 1.0 ]))
                  "AggError"
                  "a weighted aggregate with no weight"

              let huge =
                  table
                      [ "g", StringType, [ Str "a"; Str "a" ]
                        "x", FloatType, [ Float 1e308; Float 1e308 ]
                        "w", FloatType, [ Float 1e300; Float 1e300 ] ]

              Expect.equal
                  (verdict [ GroupBy([ "g" ], [ wagg AggFn.WeightedSum "x" "w" ]) ] huge)
                  "OverflowError"
                  "a weighted total past the float range"

              let ints3 =
                  table
                      [ "g", StringType, [ Str "a"; Str "a" ]
                        "x", IntType, [ Int 1; Int 2 ]
                        "w", FloatType, [ Float 1.0; Float 1.0 ] ]

              Expect.equal
                  (typeOf "r" (ok (eval [ GroupBy([ "g" ], [ wagg AggFn.WeightedSum "x" "w" ]) ] ints3)))
                  FloatType
                  "a weighted aggregate answers a float"

              let empty = table [ "g", StringType, []; "x", FloatType, [] ]

              Expect.equal
                  (Column.length (ok (eval [ GroupBy([ "g" ], [ agg AggFn.Sum "x" ]) ] empty)).Columns.Head)
                  0
                  "an empty table has no group"

          testCase "a pivot refuses every weighted aggregate and admits every other"
          <| fun () ->
              let t =
                  table
                      [ "k", StringType, [ Str "a"; Str "b" ]
                        "c", StringType, [ Str "p"; Str "q" ]
                        "x", FloatType, [ Float 1.0; Float 2.0 ] ]

              for c in FSharpType.GetUnionCases(typeof<AggFn>, true) do
                  let fn = FSharpValue.MakeUnion(c, [||]) :?> AggFn

                  let step =
                      Pivot
                          { Index = [ "k" ]
                            On = "c"
                            Values = "x"
                            Agg = fn }

                  let expected = if Column.isWeighted fn then "AggError" else "ok"
                  Expect.equal (verdict [ step ] t) expected (sprintf "pivot with %s" c.Name) ]

// ── the claims: steps ──────────────────────────────────────────────────────────────────────────────

let private sample =
    table
        [ "g", StringType, [ Str "b"; Null; Str "a"; Str "b"; Null; Str "a" ]
          "x", FloatType, [ Null; Float 2.0; Float nan; Float 1.0; Float -0.0; Float 0.0 ]
          "i", IntType, [ Int 3; Int 1; Int 3; Int 2; Int 1; Int 5 ]
          "s", StringType, [ Str "p"; Null; Str "q"; Str "r"; Str "s"; Str "t" ] ]

let private stepTests =
    testList
        "the step cards' claims"
        [ testCase "filter keeps a row only where its predicate is true"
          <| fun () ->
              let rows steps =
                  Column.length (ok (eval steps sample)).Columns.Head

              Expect.equal
                  (rows [ Filter(Binary(BinOp.Gt, Col "x", Lit(Float 0.5))) ])
                  3
                  "the null row is dropped; NaN orders above every number"

              Expect.equal (rows [ Filter(Col "x") ]) 0 "a value that is not a boolean drops its row"
              Expect.equal (rows [ Filter(Lit(Str "yes")) ]) 0 "a string predicate drops every row"

              expectVerdict
                  "TypeError"
                  [ Filter(Binary(BinOp.Gt, Binary(BinOp.Add, Col "s", Lit(Int 1)), Lit(Int 0))) ]
                  sample
                  "an operator over a type it does not take"

              expectVerdict
                  "UnboundParam"
                  [ Filter(Binary(BinOp.Gt, Col "x", Param "p")) ]
                  sample
                  "an unbound parameter"

          testCase "project keeps and renames, in the order listed"
          <| fun () ->
              let t = ok (eval [ Project [ "i", "b"; "x", "a"; "i", "c" ] ] sample)

              Expect.equal
                  (t.Schema |> List.map _.Name)
                  [ "b"; "a"; "c" ]
                  "the listed order, one column under two names"

              expectVerdict "TypeError" [ Project [ "x", "z"; "i", "z" ] ] sample "an output name listed twice"

          testCase "derive adds or replaces a column"
          <| fun () ->
              let t = ok (eval [ Transform.Derive("x", Lit(Int 7)) ] sample)

              Expect.equal
                  (t.Schema |> List.map _.Name)
                  (sample.Schema |> List.map _.Name)
                  "the column is replaced in place"

              Expect.equal (cells "x" t) (List.replicate 6 (Int 7)) "with the derived value"

              expectVerdict
                  "OverflowError"
                  [ derive (Binary(BinOp.Add, Lit(Int Int32.MaxValue), Lit(Int 1))) ]
                  one
                  "int32 arithmetic past the range"

              expectVerdict "ok" [ derive (Binary(BinOp.Add, Lit(Int Int32.MaxValue), Lit(Int 0))) ] one "and at it"
              expectVerdict "ArityError" [ derive (fn ScalarFn.Abs []) ] one "a function with too few arguments"
              expectVerdict "FunctionError" [ derive (Call("nope", [])) ] one "a call to no defined function"

              expectVerdict
                  "InvalidKnots"
                  [ derive (Interpolate(Col "u", [ 0.0, 1.0 ], InterpKind.Linear, InterpOutside.Clamp)) ]
                  one
                  "one knot"

              expectVerdict
                  "InvalidKnots"
                  [ derive (Interpolate(Col "u", [ 1.0, 1.0; 0.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)) ]
                  one
                  "decreasing knots"

              expectVerdict
                  "ok"
                  [ derive (Interpolate(Col "u", [ 0.0, 1.0; 1.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)) ]
                  one
                  "two increasing knots"

          testCase "groupBy answers its groups in first-appearance order, a null key a group of its own"
          <| fun () ->
              let t = ok (eval [ GroupBy([ "g" ], [ agg AggFn.Count "i" ]) ] sample)
              Expect.equal (cells "g" t) [ Str "b"; Null; Str "a" ] "first appearance, null its own group"
              Expect.equal (cells "r" t) [ Int 2; Int 2; Int 2 ] "each group's rows"

              Expect.equal
                  ((ok (eval [ GroupBy([], [ agg AggFn.Count "i" ]) ] sample)) |> cells "r")
                  [ Int 6 ]
                  "no key: one group"

              expectVerdict
                  "TypeError"
                  [ GroupBy([ "g" ], [ agg AggFn.Sum "x"; agg AggFn.Mean "x" ]) ]
                  sample
                  "an output named twice"

              expectVerdict
                  "TypeError"
                  [ GroupBy([ "g" ], [ { agg AggFn.Sum "x" with Name = "g" } ]) ]
                  sample
                  "an output named as a key"

          testCase "join suffixes, keeps order and matches by type and value"
          <| fun () ->
              let right =
                  table
                      [ "i", IntType, [ Int 3; Int 9; Int 3 ]
                        "v", StringType, [ Str "p"; Str "q"; Str "r" ] ]

              let t =
                  ok (eval [ Project [ "i", "i" ]; Join(Embedded right, [ "i", "i" ], JoinKind.Left) ] sample)

              Expect.equal
                  (cells "i" t)
                  [ Int 3; Int 3; Int 1; Int 3; Int 3; Int 2; Int 1; Int 5 ]
                  "each left row with each match, in order"

              Expect.equal
                  (cells "v" t)
                  [ Str "p"; Str "r"; Null; Str "p"; Str "r"; Null; Null; Null ]
                  "an unmatched row has nulls"

              Expect.isTrue (t.Schema |> List.exists (fun f -> f.Name = "i_right")) "the suffix _right"

              let twice =
                  ok (
                      eval
                          [ Project [ "i", "i"; "i", "i_right" ]
                            Join(Embedded right, [ "i", "i" ], JoinKind.Inner) ]
                          sample
                  )

              Expect.isTrue (twice.Schema |> List.exists (fun f -> f.Name = "i_right_2")) "then _right_2"

              let strKeys = table [ "k", StringType, [ Str "3" ] ]
              let none = ok (eval [ Join(Embedded strKeys, [ "i", "k" ], JoinKind.Inner) ] sample)
              Expect.equal (Column.length none.Columns.Head) 0 "keys of two types match no row, and are not refused"

              expectVerdict
                  "UnresolvedSource"
                  [ Join(Ref "nope", [ "i", "i" ], JoinKind.Inner) ]
                  sample
                  "a named source the evaluation lacks"

          testCase "window: the output must be new, ntile needs a bucket"
          <| fun () ->
              let w f =
                  Window
                      { PartitionBy = [ "g" ]
                        OrderBy = [ "i", SortDir.Asc ]
                        Fn = f
                        Of = "x"
                        As = "r" }

              expectVerdict
                  "TypeError"
                  [ Window
                        { PartitionBy = []
                          OrderBy = []
                          Fn = WindowFn.RowNumber
                          Of = "x"
                          As = "x" } ]
                  sample
                  "an output naming an input column"

              expectVerdict "TypeError" [ w (WindowFn.NTile 0) ] sample "ntile under one bucket"
              expectVerdict "ok" [ w (WindowFn.NTile 1) ] sample "ntile at one"
              expectVerdict "ok" [ w (WindowFn.NTile Int32.MaxValue) ] sample "ntile at the int32 top"

              let c = parameter (cardOf "compute.window-fn.ntile") "n"

              Expect.equal
                  c.Type
                  (Describe.ParameterType.Integer(Some 1, Some Int32.MaxValue))
                  "the card's range is the one measured"

              let t = ok (eval [ w WindowFn.Lag ] sample)

              Expect.equal
                  (t.Schema |> List.map _.Name)
                  [ "g"; "x"; "i"; "s"; "r" ]
                  "rows are not collapsed and keep their columns"

          testCase "pivot: one column per value, ascending; index rows in first-appearance order"
          <| fun () ->
              let t =
                  ok (
                      eval
                          [ Pivot
                                { Index = [ "i" ]
                                  On = "g"
                                  Values = "x"
                                  Agg = AggFn.Count } ]
                          sample
                  )

              Expect.equal
                  (t.Schema |> List.map _.Name)
                  [ "i"; "a"; "b" ]
                  "the pivot values ascending; a null value makes no column"

              Expect.equal (cells "i" t) [ Int 3; Int 1; Int 2; Int 5 ] "index rows in first-appearance order"

          testCase "unpivot writes variable and value, and needs a common type"
          <| fun () ->
              let t = ok (eval [ Unpivot([ "g" ], [ "i" ]) ] sample)

              Expect.equal
                  (t.Schema |> List.map _.Name)
                  [ "g"; "variable"; "value" ]
                  "the id columns, then variable and value"

              Expect.equal (cells "variable" t) (List.replicate 6 (Str "i")) "the melted column's name"
              expectVerdict "TypeError" [ Unpivot([ "g" ], [ "x"; "s" ]) ] sample "a float beside a string"

          testCase "sort is stable, nulls last both ways, NaN above every number"
          <| fun () ->
              let asc = ok (eval [ Sort [ Slot.Lit "x", SortDir.Asc ] ] sample)

              Expect.equal
                  (cells "i" asc)
                  [ Int 1; Int 5; Int 2; Int 1; Int 3; Int 3 ]
                  "ascending: zeros stable, then 1, 2, NaN, null"

              Expect.equal (cells "x" asc |> List.last) Null "null last ascending"
              let desc = ok (eval [ Sort [ Slot.Lit "x", SortDir.Desc ] ] sample)
              Expect.isTrue (Double.IsNaN(flt (cells "x" desc).Head)) "NaN first descending"
              Expect.equal (cells "x" desc |> List.last) Null "null last descending"
              expectVerdict "UnboundParam" [ Sort [ Slot.Param "p", SortDir.Asc ] ] sample "an unbound parameter"

          testCase "distinct keeps each row once, where it first appears"
          <| fun () ->
              Expect.equal
                  (cells "i" (ok (eval [ Project [ "i", "i" ]; Distinct ] sample)))
                  [ Int 3; Int 1; Int 2; Int 5 ]
                  "first appearance"

          testCase "limit keeps n rows after the offset, over the card's range and past it"
          <| fun () ->
              let rowsOf n o =
                  Column.length (ok (eval [ Limit(Slot.Lit n, Slot.Lit o) ] sample)).Columns.Head

              let r = rng 6230

              for _ in 1..200 do
                  let n = r.Next 9
                  let o = r.Next 9
                  Expect.equal (rowsOf n o) (max 0 (min n (6 - o))) (sprintf "limit %d offset %d" n o)

              Expect.equal (rowsOf 0 0) 0 "n at zero keeps none"
              Expect.equal (rowsOf Int32.MaxValue 0) 6 "n at the int32 top keeps all"
              Expect.equal (rowsOf 1 Int32.MaxValue) 0 "an offset at the top skips all"

              Expect.equal
                  (cells "i" (ok (eval [ Limit(Slot.Lit 2, Slot.Lit 1) ] sample)))
                  [ Int 1; Int 3 ]
                  "in input order"

              let c = cardOf "compute.transform.limit"

              Expect.equal
                  (parameter c "n").Type
                  (Describe.ParameterType.Integer(Some 0, Some Int32.MaxValue))
                  "n's range"

              Expect.equal
                  (parameter c "offset").Default
                  (Some(Describe.DefaultValue.Integer 0))
                  "offset defaults to zero"

              let wire n o =
                  JObj [ "$type", JStr "limit"; "n", n; "offset", o ]
                  |> DataFrameCodec.decodeTransform
                  |> Result.isOk

              Expect.isTrue (wire (JInt Int32.MaxValue) (JInt 0)) "the top of the range reads"
              Expect.isFalse (wire (JFloat 2147483648.0) (JInt 0)) "one past it does not"
              // Below the range the evaluator reads a negative as zero; the card admits from zero.
              Expect.equal (rowsOf -1 0) 0 "a negative n keeps none"
              Expect.equal (rowsOf 1 -1) 1 "a negative offset skips none"

          testCase "union appends by name; intersect and except keep this table's multiplicity"
          <| fun () ->
              let ints xs = table [ "i", IntType, xs ]
              let mine = [ Project [ "i", "i" ] ]
              let u = ok (eval (mine @ [ Union(Embedded(ints [ Int 9 ])) ]) sample)

              Expect.equal
                  (cells "i" u)
                  [ Int 3; Int 1; Int 3; Int 2; Int 1; Int 5; Int 9 ]
                  "this table's rows, then the source's"

              let n =
                  ok (eval (mine @ [ Intersect(Embedded(ints [ Int 1; Int 3; Int 3; Int 3 ])) ]) sample)

              Expect.equal (cells "i" n) [ Int 3; Int 1; Int 3; Int 1 ] "as often as this table holds it"
              let x = ok (eval (mine @ [ Except(Embedded(ints [ Int 1; Int 3 ])) ]) sample)
              Expect.equal (cells "i" x) [ Int 2; Int 5 ] "every row the source holds at all is dropped"

              for step in
                  [ Union(Embedded(table [ "q", IntType, [ Int 1 ] ]))
                    Intersect(Embedded(table [ "q", IntType, [ Int 1 ] ]))
                    Except(Embedded(table [ "q", IntType, [ Int 1 ] ])) ] do
                  expectVerdict "JoinError" (mine @ [ step ]) sample "columns that do not match by name"

              expectVerdict
                  "TypeError"
                  (mine @ [ Union(Embedded(table [ "i", StringType, [ Str "z" ] ])) ])
                  sample
                  "a pair with no common type"

          testCase "define changes no table; its refusals"
          <| fun () ->
              let def name ps body =
                  Define
                      { Name = name
                        Params = ps
                        Body = body }

              let p n = { Name = n; Default = None }

              let t =
                  ok (eval [ def "twice" [ p "v" ] (Binary(BinOp.Mul, Arg "v", Lit(Int 2))) ] sample)

              Expect.equal t sample "the table is unchanged"

              let called =
                  ok (
                      eval
                          [ def "twice" [ p "v" ] (Binary(BinOp.Mul, Arg "v", Lit(Int 2)))
                            Transform.Derive("z", Call("twice", [ Col "i" ])) ]
                          sample
                  )

              Expect.equal
                  (cells "z" called)
                  (cells "i" sample
                   |> List.map (fun c ->
                       match c with
                       | Int v -> Int(2 * v)
                       | o -> o))
                  "a call is expanded inline"

              expectVerdict
                  "FunctionError"
                  [ def "f" [ p "v" ] (Arg "v"); def "f" [ p "v" ] (Arg "v") ]
                  sample
                  "a function defined twice"

              expectVerdict "FunctionError" [ def "f" [ p "v"; p "v" ] (Arg "v") ] sample "a parameter named twice"
              expectVerdict "FunctionError" [ def "f" [ p "v" ] (Col "i") ] sample "a body reading a column"

              expectVerdict
                  "RecursiveFunction"
                  [ def "f" [ p "v" ] (Call("g", [ Arg "v" ]))
                    def "g" [ p "v" ] (Call("f", [ Arg "v" ]))
                    Transform.Derive("z", Call("f", [ Col "i" ])) ]
                  sample
                  "a cycle"

              expectVerdict
                  "ArityError"
                  [ def "f" [ p "v" ] (Arg "v"); Transform.Derive("z", Call("f", [])) ]
                  sample
                  "a call with too few arguments"

              let doubling =
                  [ for k in 1..40 ->
                        def
                            (sprintf "f%d" k)
                            [ p "v" ]
                            (if k = 1 then
                                 Binary(BinOp.Add, Arg "v", Arg "v")
                             else
                                 Call(sprintf "f%d" (k - 1), [ Call(sprintf "f%d" (k - 1), [ Arg "v" ]) ])) ]

              expectVerdict
                  "ExpansionTooLarge"
                  (doubling @ [ Transform.Derive("z", Call("f40", [ Col "i" ])) ])
                  sample
                  "an expansion past the bound" ]

// ── the claims: window functions ───────────────────────────────────────────────────────────────────

let private windowOf (f: WindowFn) (xs: Cell list) (order: int list) : Cell list =
    let t = table [ "o", IntType, order |> List.map Int; "x", FloatType, xs ]

    cells
        "r"
        (ok (
            eval
                [ Window
                      { PartitionBy = []
                        OrderBy = [ "o", SortDir.Asc ]
                        Fn = f
                        Of = "x"
                        As = "r" } ]
                t
        ))

let private windowTests =
    testList
        "the window cards' claims"
        [ testCase "over seeded random columns, every window function answers what its card says"
          <| fun () ->
              let r = rng 6231

              for _ in 1..150 do
                  let n = 1 + r.Next 10
                  let xs = randomFloats r n
                  let order = [ 0 .. n - 1 ]
                  let at f = windowOf f xs order
                  Expect.equal (at WindowFn.RowNumber) [ for k in 1..n -> Int k ] "rowNumber from one"
                  Expect.equal (at WindowFn.Lag) (Null :: (xs |> List.take (n - 1))) "lag"
                  Expect.equal (at WindowFn.Lead) ((xs |> List.skip 1) @ [ Null ]) "lead"

                  let running (pick: float -> float -> float) =
                      xs
                      |> List.scan
                          (fun acc c ->
                              match acc, c with
                              | None, Float v -> Some v
                              | Some a, Float v -> Some(pick a v)
                              | a, _ -> a)
                          None
                      |> List.tail

                  let asCell =
                      function
                      | Some v -> Float v
                      | None -> Null

                  let sums =
                      xs
                      |> List.scan
                          (fun acc c ->
                              match c with
                              | Float v -> acc + v
                              | _ -> acc)
                          0.0
                      |> List.tail

                  List.iter2
                      (fun e a -> Expect.isTrue (close e (flt a)) "cumulSum: nulls add nothing")
                      sums
                      (at WindowFn.CumulSum)

                  Expect.equal (at WindowFn.CumulMax) (running max |> List.map asCell) "cumulMax carries forward"
                  Expect.equal (at WindowFn.CumulMin) (running min |> List.map asCell) "cumulMin carries forward"

                  let trailing k =
                      xs
                      |> List.skip (max 0 (k - 2))
                      |> List.take (k - max 0 (k - 2) + 1)
                      |> presentOf

                  for k, c in List.indexed (at WindowFn.RollingSum) do
                      match trailing k, c with
                      | [], Null -> ()
                      | v, Float s -> Expect.isTrue (close s (List.sum v)) "rollingSum over the row and the two before"
                      | v, other -> failtestf "rollingSum %A over %A" other v

                  for k, c in List.indexed (at WindowFn.RollingMean) do
                      match trailing k, c with
                      | [], Null -> ()
                      | v, Float s ->
                          Expect.isTrue (close s (List.average v)) "rollingMean over the row and the two before"
                      | v, other -> failtestf "rollingMean %A over %A" other v

                  let b = 1 + r.Next 7
                  let size = n / b
                  let extra = n % b

                  let expected =
                      [ for k in 0 .. n - 1 ->
                            let big = extra * (size + 1)

                            Int(
                                if k < big then
                                    k / (size + 1) + 1
                                else
                                    extra + (if size = 0 then 0 else (k - big) / size) + 1
                            ) ]

                  Expect.equal (at (WindowFn.NTile b)) expected (sprintf "ntile %d over %d rows" b n)

          testCase "ranks: dense and competition, and the deprecated rank is the dense one"
          <| fun () ->
              let ks = [ Float 1.0; Float 2.0; Float 2.0; Float 3.0 ]
              let t = table [ "x", FloatType, ks ]

              let rank f =
                  cells
                      "r"
                      (ok (
                          eval
                              [ Window
                                    { PartitionBy = []
                                      OrderBy = [ "x", SortDir.Asc ]
                                      Fn = f
                                      Of = "x"
                                      As = "r" } ]
                              t
                      ))

              Expect.equal (rank WindowFn.DenseRank) [ Int 1; Int 2; Int 2; Int 3 ] "dense"
              Expect.equal (rank WindowFn.CompetitionRank) [ Int 1; Int 2; Int 2; Int 4 ] "competition gaps"
              Expect.equal (rank WindowFn.Rank) (rank WindowFn.DenseRank) "rank is denseRank"
              Expect.equal (rank WindowFn.RowNumber) [ Int 1; Int 2; Int 3; Int 4 ] "ties numbered in input order"

          testCase "the rolling functions answer a float over an int column; a window of nulls answers null"
          <| fun () ->
              let t = table [ "o", IntType, [ Int 1; Int 2 ]; "x", IntType, [ Int 1; Int 2 ] ]

              let w f =
                  ok (
                      eval
                          [ Window
                                { PartitionBy = []
                                  OrderBy = [ "o", SortDir.Asc ]
                                  Fn = f
                                  Of = "x"
                                  As = "r" } ]
                          t
                  )

              Expect.equal (typeOf "r" (w WindowFn.RollingSum)) FloatType "rollingSum"
              Expect.equal (typeOf "r" (w WindowFn.RollingMean)) FloatType "rollingMean"
              Expect.equal (windowOf WindowFn.RollingMean [ Null; Null ] [ 0; 1 ]) [ Null; Null ] "nulls only" ]

// ── the claims: scalar functions ───────────────────────────────────────────────────────────────────

let private scalarTests =
    let value e =
        match scalarOf e with
        | Ok(c, _) -> c
        | Error e -> failtestf "refused: %s" e

    let refusal e =
        match scalarOf e with
        | Ok(c, _) -> failtestf "answered %A" c
        | Error e -> e

    let f x = Lit(Float x)
    let i x = Lit(Int x)
    let s x = Lit(Str x)
    let d x = Lit(Date x)

    testList
        "the scalar cards' claims"
        [ testCase "over seeded random values, every scalar function answers what its card says"
          <| fun () ->
              let r = rng 6232
              let alphabet = "ab c\tAB"

              let str () =
                  String(Array.init (r.Next 8) (fun _ -> alphabet.[r.Next alphabet.Length]))

              for _ in 1..300 do
                  let x = Math.Round(r.NextDouble() * 20.0 - 10.0, r.Next 3)

                  Expect.equal
                      (value (fn ScalarFn.Round [ f x ]))
                      (Float(Math.Round(x, MidpointRounding.AwayFromZero)))
                      (sprintf "round %g" x)

                  Expect.equal (value (fn ScalarFn.Floor [ f x ])) (Float(floor x)) "floor"
                  Expect.equal (value (fn ScalarFn.Ceil [ f x ])) (Float(ceil x)) "ceil"
                  Expect.equal (value (fn ScalarFn.Abs [ f x ])) (Float(abs x)) "abs"

                  let a = str ()
                  let b = str ()
                  Expect.equal (value (fn ScalarFn.Length [ s a ])) (Int a.Length) "length"
                  Expect.equal (value (fn ScalarFn.Lower [ s a ])) (Str(a.ToLowerInvariant())) "lower"
                  Expect.equal (value (fn ScalarFn.Upper [ s a ])) (Str(a.ToUpperInvariant())) "upper"
                  Expect.equal (value (fn ScalarFn.Trim [ s a ])) (Str(a.Trim())) "trim"
                  Expect.equal (value (fn ScalarFn.Concat [ s a; s b ])) (Str(a + b)) "concat"

                  Expect.equal
                      (value (fn ScalarFn.IndexOf [ s a; s b ]))
                      (Int(a.IndexOf(b, StringComparison.Ordinal)))
                      "indexOf from zero"

                  let replaced =
                      if b = "" then
                          a
                      else
                          a.Replace(b, "X", StringComparison.Ordinal)

                  Expect.equal (value (fn ScalarFn.Replace [ s a; s b; s "X" ])) (Str replaced) "replace"

                  let start = r.Next 10 - 2
                  let len = r.Next 6
                  let st = max 0 start

                  let expected =
                      if st >= a.Length then
                          ""
                      else
                          a.Substring(st, min len (a.Length - st))

                  Expect.equal
                      (value (fn ScalarFn.Substr [ s a; i start; i len ]))
                      (Str expected)
                      (sprintf "substr %d %d" start len)

                  let day () =
                      DateOnly(1 + r.Next 9998, 1, 1).AddDays(r.Next 365)

                  let d1 = day ()
                  let d2 = day ()

                  let iso (x: DateOnly) =
                      x.ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)

                  Expect.equal
                      (value (fn ScalarFn.DateDiffDays [ d (iso d1); d (iso d2) ]))
                      (Int(d2.DayNumber - d1.DayNumber))
                      "dateDiffDays: the second less the first"

                  let monday = d1.AddDays(-((int d1.DayOfWeek + 6) % 7))
                  let quarter = DateOnly(d1.Year, ((d1.Month - 1) / 3) * 3 + 1, 1)

                  for unit, expected in
                      [ "year", DateOnly(d1.Year, 1, 1)
                        "quarter", quarter
                        "month", DateOnly(d1.Year, d1.Month, 1)
                        "week", monday
                        "day", d1 ] do
                      Expect.equal
                          (value (fn ScalarFn.DateTrunc [ s unit; d (iso d1) ]))
                          (Date(iso expected))
                          (sprintf "dateTrunc %s of %s" unit (iso d1))

                  Expect.equal (value (fn ScalarFn.DatePart [ s "month"; d (iso d1) ])) (Int d1.Month) "datePart month"

          testCase "the extremes and refusals the scalar cards state"
          <| fun () ->
              Expect.equal (value (fn ScalarFn.Round [ f -2.5 ])) (Float -3.0) "halves away from zero"
              Expect.equal (value (fn ScalarFn.Round [ Lit(Decimal "2.5") ])) (Decimal "3") "a decimal too"

              Expect.equal
                  (value (fn ScalarFn.Abs [ i (Int32.MinValue + 1) ]))
                  (Int Int32.MaxValue)
                  "the int32 absolute value at its edge"

              Expect.notEqual
                  (scalarOf (fn ScalarFn.Abs [ i Int32.MinValue ]) |> Result.isOk)
                  true
                  "the smallest int32 has no int32 absolute value"

              Expect.equal (value (fn ScalarFn.Sqrt [ f -1.0 ])) Null "sqrt of a negative"
              Expect.equal (refusal (fn ScalarFn.Sqrt [ Lit(Decimal "4") ])) "TypeError" "sqrt of a decimal"
              Expect.equal (value (fn ScalarFn.Ln [ f 0.0 ])) Null "ln of zero"
              Expect.equal (value (fn ScalarFn.Log10 [ f -1.0 ])) Null "log10 below zero"
              Expect.equal (value (fn ScalarFn.Exp [ f 1000.0 ])) (Float infinity) "exp overflow is infinity"
              Expect.equal (value (fn ScalarFn.Exp [ f -1000.0 ])) (Float 0.0) "exp underflow is zero"

              for g in [ ScalarFn.Exp; ScalarFn.Ln; ScalarFn.Log10 ] do
                  Expect.equal (refusal (fn g [ Lit(Decimal "2") ])) "TypeError" (sprintf "%A of a decimal" g)

              Expect.equal (value (fn ScalarFn.Pow [ i 2; i 3 ])) (Int 8) "an int to a non-negative int is an int"
              Expect.equal (value (fn ScalarFn.Pow [ i 2; i -1 ])) (Float 0.5) "under a negative one a float"
              Expect.equal (value (fn ScalarFn.Pow [ f -8.0; f 0.5 ])) Null "a negative base to a fractional power"
              Expect.equal (value (fn ScalarFn.Pow [ f 0.0; f -1.0 ])) Null "zero to a negative power"

              Expect.equal
                  (value (fn ScalarFn.Pow [ i 46340; i 2 ]))
                  (Int(46340 * 46340))
                  "an int power inside the range"

              Expect.equal (refusal (fn ScalarFn.Pow [ i 46341; i 2 ])) "OverflowError" "and one past it"
              Expect.equal (refusal (fn ScalarFn.Pow [ Lit(Decimal "2"); i 2 ])) "TypeError" "pow of a decimal"
              Expect.equal (value (fn ScalarFn.Least [ i 1; f 2.0 ])) (Int 1) "the winner keeps its type"
              Expect.equal (value (fn ScalarFn.Greatest [ i 1; f 2.0 ])) (Float 2.0) "either way"
              Expect.equal (value (fn ScalarFn.Least [ Lit Null; f 2.0 ])) Null "a null argument answers null"
              Expect.equal (refusal (fn ScalarFn.Greatest [])) "ArityError" "greatest of nothing"
              Expect.equal (refusal (fn ScalarFn.Least [ s "a"; i 1 ])) "TypeError" "no common type"
              Expect.equal (value (fn ScalarFn.Concat [ Lit Null; s "!" ])) Null "concat of a null"
              Expect.equal (value (fn ScalarFn.Concat [ s "a"; i 1 ])) (Str "a1") "a non-string is written as its text"
              Expect.equal (value (fn ScalarFn.Length [ Lit Null ])) Null "length of a null"
              Expect.equal (value (fn ScalarFn.IndexOf [ s "abc"; s "" ])) (Int 0) "an empty text is at zero"
              Expect.equal (value (fn ScalarFn.IndexOf [ s "abc"; s "z" ])) (Int -1) "absent is minus one"

              Expect.equal
                  (refusal (fn ScalarFn.DatePart [ s "hour"; d "2024-01-01" ]))
                  "TypeError"
                  "a part that is not year, month or day"

              Expect.equal
                  (refusal (fn ScalarFn.DateTrunc [ s "hour"; d "2024-01-01" ]))
                  "TypeError"
                  "a unit that is not one of the five"

              Expect.equal
                  (refusal (fn ScalarFn.DateTrunc [ s "week"; d "0000-01-01" ]))
                  "OverflowError"
                  "the week of the first day a date holds"

              Expect.equal
                  (refusal (fn ScalarFn.DateTrunc [ s "week"; d "0000-01-02" ]))
                  "OverflowError"
                  "and the second"

              Expect.equal
                  (value (fn ScalarFn.DateTrunc [ s "week"; d "0000-01-03" ]))
                  (Date "0000-01-03")
                  "the third is a Monday"

              Expect.equal
                  (value (fn ScalarFn.DateTrunc [ s "month"; Lit(Timestamp "2024-03-31T23:30:00Z") ]))
                  (Date "2024-03-01")
                  "an instant is read as its UTC day"

              Expect.equal (refusal (fn ScalarFn.Abs [ s "a" ])) "TypeError" "abs of a string"
              Expect.equal (refusal (fn ScalarFn.Length [ i 1 ])) "TypeError" "length of an int" ]

// ── the claims: fit, predict, kmeans, bootstrap ───────────────────────────────────────────────────

let private fitData =
    table
        [ "g", StringType, List.replicate 8 (Str "a")
          "x", FloatType, [ for k in 1..8 -> Float(float k) ]
          "y", FloatType, [ 2.0; 3.0; 5.0; 4.0; 7.0; 8.0; 8.0; 11.0 ] |> List.map Float ]

let private fitSpec family link =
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
        { MaxIter = Slot.Lit 50
          Tol = Slot.Lit 1e-8 }
      Output = FitOutput.Coefficients
      StdErrors = FitStdErrors.Classical }

let private kmeansSpec k =
    { GroupBy = [ "g" ]
      Features = [ "x", Col "x"; "y", Col "y" ]
      Standardise = false
      K = Slot.Lit k
      Restarts = 2
      MaxIterations = 25
      Seed = Slot.Lit 11L
      Silhouette = false
      Output = KMeansOutput.Assignments }

let private bootstrapSpec =
    { GroupBy = [ "g" ]
      Cluster = None
      Replicates = Slot.Lit 20
      Seed = Slot.Lit 7L
      Aggregates = [ agg AggFn.Mean "y" ]
      Level = None
      Output = BootstrapOutput.Summary }

let private modelTests =
    let fitV f = verdict [ Fit f ] fitData
    let g = fitSpec FitFamily.Gaussian FitLink.Identity

    testList
        "the modelling cards' claims"
        [ testCase "fit: the bounds each member states, from both sides"
          <| fun () ->
              Expect.equal (fitV g) "ok" "a gaussian fit"
              Expect.equal (fitV (fitSpec FitFamily.Gaussian FitLink.Logit)) "UnsupportedFit" "an unadmitted pair"

              for p, expected in
                  [ 0.5, "FitError"
                    0.999, "FitError"
                    1.0, "ok"
                    1.5, "ok"
                    0.0, "ok"
                    nan, "FitError"
                    infinity, "FitError" ] do
                  Expect.equal
                      (fitV (fitSpec (FitFamily.Tweedie p) FitLink.Log))
                      expected
                      (sprintf "tweedie power %g" p)

              for t, expected in
                  [ 0.0, "FitError"
                    -1.0, "FitError"
                    1e-3, "ok"
                    2.0, "ok"
                    infinity, "FitError" ] do
                  let counts =
                      table
                          [ "g", StringType, List.replicate 8 (Str "a")
                            "x", FloatType, [ for k in 1..8 -> Float(float k) ]
                            "y", FloatType, [ 0.0; 1.0; 1.0; 3.0; 2.0; 5.0; 4.0; 9.0 ] |> List.map Float ]

                  let v =
                      verdict [ Fit(fitSpec (FitFamily.NegativeBinomial(Some t)) FitLink.Log) ] counts

                  Expect.equal (v = "FitError") (expected = "FitError") (sprintf "negative binomial theta %g: %s" t v)

              let ridge r sf =
                  { g with
                      Ridge = Some(Slot.Lit r)
                      StdErrors = sf }

              Expect.equal (fitV (ridge 0.0 FitStdErrors.Classical)) "ok" "a ridge of zero"

              Expect.equal
                  (fitV (ridge 1.0 FitStdErrors.Classical))
                  "ok"
                  "a ridge above zero under gaussian identity, classical"

              Expect.equal (fitV (ridge -1e-9 FitStdErrors.Classical)) "FitError" "a ridge below zero"
              Expect.equal (fitV (ridge 1.0 FitStdErrors.HC3)) "FitError" "a ridge with a sandwich"

              Expect.equal
                  (fitV
                      { fitSpec FitFamily.Gaussian FitLink.Log with
                          Ridge = Some(Slot.Lit 1.0) })
                  "FitError"
                  "a ridge under another link"

              Expect.equal
                  (fitV
                      { g with
                          Control =
                              { MaxIter = Slot.Lit 0
                                Tol = Slot.Lit 1e-8 } })
                  "FitError"
                  "no iteration"

              Expect.equal
                  (fitV
                      { g with
                          Control =
                              { MaxIter = Slot.Lit 1
                                Tol = Slot.Lit 1e-8 } })
                  "ok"
                  "one iteration of a closed form"

              Expect.equal
                  (fitV
                      { g with
                          Control =
                              { MaxIter = Slot.Lit 25
                                Tol = Slot.Lit 0.0 } })
                  "FitError"
                  "a tolerance of zero"

          testCase "fit: standard errors are classical by default"
          <| fun () ->
              let c = cardOf "compute.transform.fit"

              Expect.equal
                  (parameter c "stdErrors").Default
                  (Some(Describe.DefaultValue.String "classical"))
                  "the card's default"

              let written = DataFrameCodec.encodeTransform (Fit g)

              let stripped =
                  match written with
                  | JObj ms -> JObj(ms |> List.filter (fst >> (<>) "stdErrors"))
                  | other -> other

              match DataFrameCodec.decodeTransform stripped with
              | Ok(Fit read) ->
                  Expect.equal read.StdErrors FitStdErrors.Classical "an omitted stdErrors reads as classical"
              | other -> failtestf "%A" other

              let se (sf: FitStdErrors) =
                  cells "std_error" (ok (eval [ Fit { g with StdErrors = sf } ] fitData))

              Expect.equal (se FitStdErrors.Classical) (se FitStdErrors.Classical) "classical replays"
              Expect.notEqual (se FitStdErrors.Classical) (se FitStdErrors.HC3) "and is not HC3"

          testCase "fit: the output tables carry the columns the card names"
          <| fun () ->
              let names o =
                  (ok (eval [ Fit { g with Output = o } ] fitData)).Schema |> List.map _.Name

              Expect.containsAll (names FitOutput.Coefficients) [ "term"; "estimate"; "std_error"; "t" ] "coefficients"
              Expect.contains (names FitOutput.Fitted) "fitted" "fitted"
              Expect.contains (names FitOutput.Residuals) "residual" "residuals"

          testCase "predict: an interval is stated under the gaussian family only"
          <| fun () ->
              let predict family link interval =
                  Predict
                      { Fit = fitSpec family link
                        Model = PredictModel.Training(Embedded fitData)
                        Scale = PredictScale.Response
                        Interval = interval }

              let iv =
                  Some
                      { Kind = IntervalKind.Prediction
                        Level = Slot.Lit 0.95 }

              let t = ok (eval [ predict FitFamily.Gaussian FitLink.Identity iv ] fitData)

              Expect.containsAll
                  (t.Schema |> List.map _.Name)
                  [ "predicted"; "se_fit"; "se_pred"; "lower"; "upper" ]
                  "the predicted columns"

              Expect.equal
                  (verdict [ predict FitFamily.Poisson FitLink.Log iv ] fitData)
                  "FitError"
                  "an interval under another family"

              Expect.equal (verdict [ predict FitFamily.Poisson FitLink.Log None ] fitData) "ok" "no interval"

              expectVerdict
                  "UnresolvedSource"
                  [ Predict
                        { Fit = g
                          Model = PredictModel.Training(Ref "nope")
                          Scale = PredictScale.Response
                          Interval = None } ]
                  fitData
                  "a missing training table"

          testCase "kmeans: the bounds, the numbering and the replay"
          <| fun () ->
              let km s = verdict [ KMeans s ] fitData
              Expect.equal (km (kmeansSpec 1)) "KMeansError" "k below two"
              Expect.equal (km (kmeansSpec 2)) "ok" "k at two"
              Expect.equal (km (kmeansSpec 8)) "ok" "k at the group's rows"
              Expect.equal (km (kmeansSpec 9)) "KMeansError" "a group with fewer rows than k"
              Expect.equal (km (kmeansSpec Int32.MaxValue)) "KMeansError" "k at the int32 top, past every group"
              Expect.equal (km { kmeansSpec 2 with Restarts = 0 }) "KMeansError" "no restart"
              Expect.equal (km { kmeansSpec 2 with Restarts = 1 }) "ok" "one restart"
              Expect.equal (km { kmeansSpec 2 with MaxIterations = 0 }) "KMeansError" "no pass"
              Expect.equal (km { kmeansSpec 2 with MaxIterations = 1 }) "ok" "one pass"

              Expect.equal
                  (km
                      { kmeansSpec 2 with
                          Features = [ "x", Col "x"; "x", Col "y" ] })
                  "KMeansError"
                  "a feature named twice"

              let withNull =
                  table
                      [ "g", StringType, [ Str "a"; Str "a"; Str "a" ]
                        "x", FloatType, [ Float 1.0; Null; Float 3.0 ]
                        "y", FloatType, [ Float 1.0; Float 2.0; Float 3.0 ] ]

              Expect.equal (verdict [ KMeans(kmeansSpec 2) ] withNull) "KMeansError" "a null feature"

              let a = ok (eval [ KMeans(kmeansSpec 3) ] fitData)
              Expect.equal (ok (eval [ KMeans(kmeansSpec 3) ] fitData)) a "the same seed replays"
              Expect.equal (cells "cluster" a |> List.min) (Int 1) "clusters are numbered from one"
              Expect.equal (typeOf "cluster" a) IntType "as ints"

              let k = cardOf "compute.transform.kmeans"

              Expect.equal
                  (parameter k "k").Type
                  (Describe.ParameterType.Integer(Some 2, Some Int32.MaxValue))
                  "the card's range for k"

              Expect.equal
                  (parameter k "restarts").Type
                  (Describe.ParameterType.Integer(Some 1, Some Int32.MaxValue))
                  "for restarts"

              Expect.equal
                  (parameter k "maxIterations").Type
                  (Describe.ParameterType.Integer(Some 1, Some Int32.MaxValue))
                  "for maxIterations"

          testCase "the seed is a signed 64-bit integer, written as decimal digits"
          <| fun () ->
              let read (seed: JVal) =
                  match DataFrameCodec.encodeTransform (KMeans(kmeansSpec 2)) with
                  | JObj ms ->
                      JObj(ms |> List.map (fun (n, v) -> n, (if n = "seed" then seed else v)))
                      |> DataFrameCodec.decodeTransform
                  | other -> failtestf "%A" other

              Expect.equal
                  (DataFrameCodec.encodeTransform (
                      KMeans
                          { kmeansSpec 2 with
                              Seed = Slot.Lit Int64.MaxValue }
                   )
                   |> function
                       | JObj ms -> List.find (fst >> (=) "seed") ms |> snd
                       | _ -> JStr "")
                  (JStr "9223372036854775807")
                  "decimal digits"

              Expect.isTrue (read (JStr "9223372036854775807") |> Result.isOk) "the int64 top"
              Expect.isTrue (read (JStr "-9223372036854775808") |> Result.isOk) "the int64 bottom"
              Expect.isFalse (read (JStr "9223372036854775808") |> Result.isOk) "one past the top"
              Expect.isFalse (read (JStr "-9223372036854775809") |> Result.isOk) "one past the bottom"

          testCase "bootstrap: the bounds, the replay and the standard error"
          <| fun () ->
              let bs s = verdict [ Bootstrap s ] fitData
              Expect.equal (bs bootstrapSpec) "ok" "a summary"

              Expect.equal
                  (bs
                      { bootstrapSpec with
                          Replicates = Slot.Lit 0 })
                  "BootstrapError"
                  "no replicate"

              Expect.equal
                  (bs
                      { bootstrapSpec with
                          Replicates = Slot.Lit 1 })
                  "ok"
                  "one replicate"

              Expect.equal (bs { bootstrapSpec with Aggregates = [] }) "BootstrapError" "no aggregate"

              for level, expected in
                  [ 0.0, "BootstrapError"
                    1.0, "BootstrapError"
                    -0.1, "BootstrapError"
                    1e-9, "ok"
                    0.9, "ok"
                    1.0 - 1e-9, "ok" ] do
                  Expect.equal
                      (bs
                          { bootstrapSpec with
                              Level = Some level })
                      expected
                      (sprintf "level %g" level)

              let clustered =
                  table
                      [ "g", StringType, List.replicate 3 (Str "a")
                        "c", StringType, [ Str "p"; Null; Str "q" ]
                        "y", FloatType, [ Float 1.0; Float 2.0; Float 3.0 ] ]

              Expect.equal
                  (verdict
                      [ Bootstrap
                            { bootstrapSpec with
                                Cluster = Some "c" } ]
                      clustered)
                  "BootstrapError"
                  "a null cluster value"

              let summary = ok (eval [ Bootstrap bootstrapSpec ] fitData)
              Expect.equal (ok (eval [ Bootstrap bootstrapSpec ] fitData)) summary "the same seed replays"

              let reps =
                  ok (
                      eval
                          [ Bootstrap
                                { bootstrapSpec with
                                    Output = BootstrapOutput.Replicates } ]
                          fitData
                  )

              let values = cells "r" reps |> List.map flt
              let m = List.average values
              let pop = sqrt (values |> List.averageBy (fun v -> (v - m) ** 2.0))

              Expect.isTrue
                  (close (flt (cells "std_error" summary).Head) pop)
                  "the population standard deviation of the replicates"

              Expect.equal (cells "replicate" reps |> List.head) (Int 1) "replicates are numbered from one"

              let level = ok (eval [ Bootstrap { bootstrapSpec with Level = Some 0.9 } ] fitData)
              let sorted = List.sort values |> Array.ofList

              let q p =
                  let h = float (sorted.Length - 1) * p in
                  let lo = int (floor h) in

                  sorted.[lo]
                  + (h - float lo) * (sorted.[min (lo + 1) (sorted.Length - 1)] - sorted.[lo])

              Expect.isTrue
                  (close (flt (cells "lower" level).Head) (q 0.05))
                  "the lower bound is the type-seven quantile"

              Expect.isTrue (close (flt (cells "upper" level).Head) (q 0.95)) "and the upper"

              let b = cardOf "compute.transform.bootstrap"

              Expect.equal
                  (parameter b "level").Type
                  (Describe.ParameterType.Number(Some 0.0, Some 1.0))
                  "the card's range for level"

              Expect.equal
                  (parameter b "replicates").Type
                  (Describe.ParameterType.Integer(Some 1, Some Int32.MaxValue))
                  "for replicates" ]

// ── the claims: every other refusal a card names ───────────────────────────────────────────────────

let private unitOf (text: string) : UnitOfMeasure =
    match Unit.parse text with
    | Ok u -> u
    | Error e -> failtestf "not a unit: %s (%A)" text e

let private refusalTests =
    let metres = Field.create "a" FloatType |> Field.withUnit (unitOf "m")
    let seconds = Field.create "b" FloatType |> Field.withUnit (unitOf "s")

    let united (fields: Field list) =
        { Schema = fields
          Columns =
            fields
            |> List.map (fun f ->
                match Column.ofCells f.Name f.Type [ Float 1.0 ] with
                | Ok c -> c
                | Error e -> failwithf "%A" e) }

    let ab = united [ metres; seconds ]

    testList
        "the cards' other refusals"
        [ testCase "two different units are refused wherever a card says so"
          <| fun () ->
              expectVerdict "UnitMismatch" [ Filter(Binary(BinOp.Gt, Col "a", Col "b")) ] ab "filter"
              expectVerdict "UnitMismatch" [ derive (Binary(BinOp.Add, Col "a", Col "b")) ] ab "derive"

              let other = united [ Field.create "a" FloatType |> Field.withUnit (unitOf "s") ]
              expectVerdict "UnitMismatch" [ Project [ "a", "a" ]; Union(Embedded other) ] ab "union"
              expectVerdict "UnitMismatch" [ Project [ "a", "a" ]; Intersect(Embedded other) ] ab "intersect"
              expectVerdict "UnitMismatch" [ Project [ "a", "a" ]; Except(Embedded other) ] ab "except"

              expectVerdict
                  "UnitMismatch"
                  [ Join(
                        Embedded(united [ Field.create "k" FloatType |> Field.withUnit (unitOf "s") ]),
                        [ "a", "k" ],
                        JoinKind.Inner
                    ) ]
                  ab
                  "join keys"

              expectVerdict
                  "ok"
                  [ Project [ "a", "a" ]; Union(Embedded(united [ metres ])) ]
                  ab
                  "one unit is not refused"

          testCase "derive's type and parameter refusals"
          <| fun () ->
              expectVerdict
                  "TypeError"
                  [ derive (Binary(BinOp.Add, Lit(Str "a"), Lit(Int 1))) ]
                  one
                  "arithmetic on a string"

              expectVerdict "UnboundParam" [ derive (Param "p") ] one "an unbound parameter"

          testCase "every scalar function refuses a wrong arity, and every one but concat a wrong type"
          <| fun () ->
              let probes =
                  [ [ Lit(Bool true) ]
                    [ Lit(Bool true); Lit(Bool true) ]
                    [ Lit(Str "year"); Lit(Bool true) ]
                    [ Lit(Str "a"); Lit(Bool true) ]
                    [ Lit(Str "a"); Lit(Str "a"); Lit(Bool true) ]
                    [ Lit(Date "2024-01-01"); Lit(Bool true) ]
                    [ Lit(Int 1); Lit(Str "a") ] ]

              for c in FSharpType.GetUnionCases(typeof<ScalarFn>, true) do
                  let f = FSharpValue.MakeUnion(c, [||]) :?> ScalarFn
                  let answers = probes |> List.map (fun args -> verdict [ derive (fn f args) ] one)
                  let token = string (Char.ToLowerInvariant c.Name.[0]) + c.Name.Substring 1

                  let card =
                      cardOf (Describe.Derive.id PipelineDeclarations.Path ("ScalarFn." + token))

                  let names = card.Signature.Refusals |> List.map _.Name
                  Expect.equal (verdict [ derive (fn f []) ] one) "ArityError" (c.Name + " of nothing")
                  Expect.contains names "ArityError" (c.Name + "'s card names it")

                  Expect.equal
                      (List.contains "TypeError" answers)
                      (List.contains "TypeError" names)
                      (c.Name + ": the card names TypeError exactly when the function answers it")

          testCase "the numeric aggregates refuse a string and a boolean column"
          <| fun () ->
              let t =
                  table
                      [ "g", StringType, [ Str "a" ]
                        "s", StringType, [ Str "q" ]
                        "b", BoolType, [ Bool true ] ]

              for f in [ AggFn.Sum; AggFn.Mean; AggFn.Median; AggFn.StdDev ] do
                  expectVerdict "AggError" [ GroupBy([ "g" ], [ agg f "s" ]) ] t (sprintf "%A of a string" f)
                  expectVerdict "AggError" [ GroupBy([ "g" ], [ agg f "b" ]) ] t (sprintf "%A of a boolean" f)

          testCase "fit, kmeans and bootstrap refuse what their cards say"
          <| fun () ->
              let g = fitSpec FitFamily.Gaussian FitLink.Identity

              expectVerdict
                  "TypeError"
                  [ Fit
                        { g with
                            Predictors = [ "d", Lit(Date "2024-01-01") ] } ]
                  fitData
                  "a date predictor"

              expectVerdict
                  "ok"
                  [ Fit
                        { g with
                            Predictors = [ "s", Lit(Str "q"); "x", Col "x" ] } ]
                  fitData
                  "a string predictor is coded"

              let separated =
                  table
                      [ "g", StringType, List.replicate 6 (Str "a")
                        "x", FloatType, [ 1.; 2.; 3.; 4.; 5.; 6. ] |> List.map Float
                        "y", FloatType, [ 0.; 0.; 0.; 1.; 1.; 1. ] |> List.map Float ]

              expectVerdict "OverflowError" [ Fit(fitSpec FitFamily.Binomial FitLink.Logit) ] separated "a separation"

              let wild =
                  table
                      [ "g", StringType, List.replicate 4 (Str "a")
                        "x", FloatType, [ 1.; 2.; 3.; 800. ] |> List.map Float
                        "y", FloatType, [ 1.; 2.; 3.; 1e300 ] |> List.map Float ]

              expectVerdict
                  "FitError"
                  [ Fit(fitSpec FitFamily.Poisson FitLink.Log) ]
                  wild
                  "a fit that does not converge"

              expectVerdict
                  "TypeError"
                  [ KMeans
                        { kmeansSpec 2 with
                            Features = [ "x", Lit(Str "q") ] } ]
                  fitData
                  "a string feature"

              expectVerdict
                  "TypeError"
                  [ Bootstrap
                        { bootstrapSpec with
                            Aggregates = [ agg AggFn.Sum "g" ] } ]
                  fitData
                  "a string aggregate"

          testCase "a refitted model is the fit step's own, bit for bit"
          <| fun () ->
              let g = fitSpec FitFamily.Gaussian FitLink.Identity

              let predicted =
                  ok (
                      eval
                          [ Predict
                                { Fit = g
                                  Model = PredictModel.Training(Embedded fitData)
                                  Scale = PredictScale.Response
                                  Interval = None } ]
                          fitData
                  )

              let fitted = ok (eval [ Fit { g with Output = FitOutput.Fitted } ] fitData)
              Expect.equal (cells "predicted" predicted) (cells "fitted" fitted) "the same bits" ]

[<Tests>]
let tests =
    testList
        "Pipeline method cards (Phase 623)"
        [ formatTests
          rosterTests
          derivationTests
          emissionTests
          specTests
          aggregateTests
          stepTests
          windowTests
          scalarTests
          modelTests
          refusalTests ]
