module Fuaran.Compute.Tests.PipelineCardExport

// ---------------------------------------------------------------------------
// Phase 623 (D623.1): the two files the pipeline cards are held by, written by `--emit-laws` and
// compared by the suite.
//
//   - `src/Fuaran.Compute.DataFrame.Describe/PipelineExamples.json`: the extract of the committed law
//     vectors the cards' texts name as examples, each its id, its call (the pipeline and its source, as
//     values) and its answer (the result table's canonical string, or the refusal). The package embeds
//     it, so a card's example is a law vector this repository certifies and not a second answer.
//   - `conformance/cards/compute-pipeline-cards.json`: every pipeline card, as one canonical
//     method-card/v1 document, derived from the extract just written (so one run writes both).
// ---------------------------------------------------------------------------

open System.IO
open Fuaran.Core
open Fuaran.Compute

/// The law files an example may be drawn from, under `conformance/laws`.
let lawFiles = [ "transform-laws.json"; "dataframe-parity.json" ]

/// The extract's path in this checkout.
let examplesPath () : string =
    Snapshots.repoFile (Path.Combine("src", "Fuaran.Compute.DataFrame.Describe", "PipelineExamples.json"))

/// The emitted card document's path in this checkout.
let cardsPath () : string =
    Path.Combine(OwnedConformance.root (), "cards", "compute-pipeline-cards.json")

let private memberOf (name: string) (v: JVal) =
    match v with
    | JObj ms -> ms |> List.tryFind (fst >> (=) name) |> Option.map snd
    | _ -> None

let private parse (text: string) : JVal =
    match Json.read ReadOptions.strict text with
    | Ok v -> v
    | Error e -> failwithf "a law vector does not read: %A" e

let private canonical (v: JVal) : string =
    match Canonical.tryWrite (Rendering.ofProfile EncodingProfile.V2) v with
    | Ok t -> t
    | Error e -> failwith e

/// Every evaluated law vector of this checkout, by id: its call and its answer.
let vectors () : Map<string, JVal * string> =
    [ for file in lawFiles do
          let doc =
              parse (File.ReadAllText(Path.Combine(OwnedConformance.root (), "laws", file)))

          match memberOf "vectors" doc with
          | Some(JArr vs) ->
              for v in vs do
                  match memberOf "id" v, memberOf "case" v, memberOf "input" v, memberOf "expected" v with
                  | Some(JStr id), Some(JStr "evalPipeline"), Some input, Some expected ->
                      match memberOf "pipeline" input, memberOf "source" input with
                      | Some(JStr pipeline), Some(JStr source) ->
                          let result =
                              match
                                  memberOf "verdict" expected, memberOf "table" expected, memberOf "error" expected
                              with
                              | Some(JStr "ok"), Some(JStr table), _ -> table
                              | Some(JStr "error"), _, Some(JStr error) -> "refused: " + error
                              | Some(JStr "error"), _, _ -> "refused"
                              | _ -> failwithf "the law vector %s states no answer" id

                          yield id, (JObj [ "pipeline", parse pipeline; "source", parse source ], result)
                      | _ -> ()
                  | _ -> ()
          | _ -> failwithf "%s holds no vectors" file ]
    |> Map.ofList

/// The extract's text: the vectors the texts name, each once, in the order the texts first name them.
let examplesText () : string =
    let all = vectors ()

    let ids =
        PipelineTexts.all
        |> List.collect (fun t -> t.Examples |> List.map _.Vector)
        |> List.distinct

    let rows =
        ids
        |> List.map (fun id ->
            match all.TryFind id with
            | Some(call, result) -> JObj [ "id", JStr id; "call", call; "result", JStr result ]
            | None -> failwithf "a card's text names the example vector `%s`, which conformance/laws does not hold" id)

    canonical (
        JObj
            [ "description",
              JStr
                  "The law vectors the pipeline method cards' examples are drawn from (Phase 623, D623.1), extracted from conformance/laws by the suite's --emit-laws."
              "vectors", JArr rows ]
    )
    + "\n"

/// The card document derived from an extract.
let cardsText (examples: string) : string =
    let d =
        PipelineDerivation.derivation
            { PipelineDerivation.inputs () with
                Examples = examples }

    match PipelineDerivation.findings d with
    | [] ->
        match Fuaran.Compute.Describe.Roster.deriveOf d.Roster with
        | Ok cards -> Fuaran.Compute.Describe.MethodCard.document cards
        | Error _ -> failwith "the roster law refuses the pipeline cards"
    | fs -> failwithf "the pipeline cards do not derive: %s" (String.concat " | " fs)

/// Both files, as (path, text): the extract, then the cards derived from it.
let emitted () : (string * string) list =
    let examples = examplesText ()
    [ examplesPath (), examples; cardsPath (), cardsText examples ]

/// Write both files with LF endings.
let write () : unit =
    for path, text in emitted () do
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, text)
