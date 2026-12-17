namespace Fuaran.Compute

// ============================================================================
//  The method cards of the dataframe pipeline's members (Phase 623, docs/decisions/D0623.1.md), derived
//  once from this package's own inputs (PipelineDerivation). A file of its own: F# initialises a file's
//  values together, and the derivation must be usable from changed inputs without these being derived.
// ============================================================================

open Fuaran.Compute.Describe

/// The method cards of the dataframe pipeline's members, in the published method-card/v1 format whose
/// record, encoder and roster law are Fuaran.Compute.Describe's: one card per pipeline step, aggregate
/// function, window function, scalar function, fit family and fit link, each card's identity, exactness
/// and signature derived from this repository's encoder, decoder, evaluator and static schema walk.
[<RequireQualifiedAccess>]
module PipelineCards =

    let private derived: Lazy<MethodCard list> =
        lazy
            (let d = PipelineDerivation.derivation (PipelineDerivation.inputs ())

             match PipelineDerivation.findings d with
             | [] ->
                 match Roster.deriveOf d.Roster with
                 | Ok cards -> cards
                 | Error fs ->
                     failwithf
                         "the pipeline cards do not derive: %s"
                         (fs |> List.map Roster.describe |> String.concat " | ")
             | fs -> failwithf "the pipeline cards do not derive: %s" (String.concat " | " fs))

    /// Every pipeline member's card: the steps, then the aggregate, window and scalar functions, then the
    /// fit families and links, each group in its union's case order.
    let cards: MethodCard list = derived.Value

    /// The card of one id (`compute.transform.group-by`), if a pipeline member has it.
    let card (id: string) : MethodCard option =
        cards |> List.tryFind (fun c -> c.Identity.Id = id)

    /// The cards as one canonical method-card/v1 document: the bytes of
    /// `conformance/cards/compute-pipeline-cards.json`.
    let document: string = MethodCard.document cards
