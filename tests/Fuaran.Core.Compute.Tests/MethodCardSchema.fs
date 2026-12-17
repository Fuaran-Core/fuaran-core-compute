namespace Fuaran.Compute.Tests

// ---------------------------------------------------------------------------
// Phase 623 (D623.1): reading the method-card/v1 format as data, for the pipeline cards.
//
// `conformance/cards/method-card-v1/` is a copy of the format's schemas at its tag v0.3.0, each file
// held to the digest `pin.json` records. The validator below implements exactly the keywords those
// schemas use; it is carried from the format's own suite
// (Fuaran.MethodCards, `tests/Fuaran.MethodCards.Tests/JsonSchema.fs` at 98421ba, Apache-2.0), the
// CORRECTED reading in which a pattern's closing `$` is ECMA-262's end of input (`\z`), not .NET's
// end-or-before-a-final-newline. `rules` states the format's §12.1 rules a schema cannot state.
// ---------------------------------------------------------------------------

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions

/// A JSON Schema validator for exactly the keywords the method card schemas use. The keyword check in
/// the suite holds that no pinned schema uses a keyword outside `supported`: one this validator did not
/// implement would otherwise be ignored and read as a pass.
module internal CardSchema =

    let supported =
        set
            [ "$schema"
              "$id"
              "$ref"
              "$defs"
              "title"
              "description"
              "type"
              "properties"
              "required"
              "additionalProperties"
              "items"
              "enum"
              "const"
              "minimum"
              "maximum"
              "minLength"
              "minItems"
              "pattern"
              "oneOf" ]

    /// Every keyword a schema document uses, at any depth (the keys under `properties` and `$defs` are
    /// names, not keywords).
    let rec keywords (e: JsonElement) : Set<string> =
        match e.ValueKind with
        | JsonValueKind.Object ->
            e.EnumerateObject()
            |> Seq.fold
                (fun acc p ->
                    let inner =
                        match p.Name with
                        | "properties"
                        | "$defs" ->
                            p.Value.EnumerateObject()
                            |> Seq.fold (fun a q -> Set.union a (keywords q.Value)) Set.empty
                        | "enum"
                        | "const"
                        | "required" -> Set.empty
                        | _ -> keywords p.Value

                    Set.add p.Name (Set.union acc inner))
                Set.empty
        | JsonValueKind.Array -> e.EnumerateArray() |> Seq.fold (fun a x -> Set.union a (keywords x)) Set.empty
        | _ -> Set.empty

    /// The pinned schemas, keyed by file name.
    type Family = { Docs: Map<string, JsonElement> }

    let load (dir: string) : Family =
        { Docs =
            Directory.GetFiles(dir, "*.schema.json")
            |> Array.map (fun f -> Path.GetFileName f, JsonDocument.Parse(File.ReadAllText f).RootElement)
            |> Map.ofArray }

    let private resolve (family: Family) (currentFile: string) (reference: string) : string * JsonElement =
        let file, pointer =
            match reference.IndexOf '#' with
            | -1 -> reference, ""
            | 0 -> currentFile, reference.Substring 1
            | i -> reference.Substring(0, i), reference.Substring(i + 1)

        let doc =
            match Map.tryFind file family.Docs with
            | Some d -> d
            | None -> failwithf "unresolved $ref %s from %s" reference currentFile

        let target =
            pointer.Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.fold (fun (e: JsonElement) seg -> e.GetProperty seg) doc

        file, target

    let private isInteger (e: JsonElement) =
        e.ValueKind = JsonValueKind.Number
        && (let d = e.GetDouble() in Math.Floor d = d && not (Double.IsInfinity d))

    let private typeMatches (e: JsonElement) (t: string) =
        match t, e.ValueKind with
        | "object", JsonValueKind.Object
        | "array", JsonValueKind.Array
        | "string", JsonValueKind.String
        | "number", JsonValueKind.Number
        | "boolean", (JsonValueKind.True | JsonValueKind.False)
        | "null", JsonValueKind.Null -> true
        | "integer", _ -> isInteger e
        | _ -> false

    let rec private jsonEqual (a: JsonElement) (b: JsonElement) =
        match a.ValueKind, b.ValueKind with
        | JsonValueKind.Number, JsonValueKind.Number -> a.GetDouble() = b.GetDouble()
        | JsonValueKind.String, JsonValueKind.String -> a.GetString() = b.GetString()
        | JsonValueKind.True, JsonValueKind.True
        | JsonValueKind.False, JsonValueKind.False
        | JsonValueKind.Null, JsonValueKind.Null -> true
        | JsonValueKind.Array, JsonValueKind.Array ->
            let xs = Seq.toList (a.EnumerateArray())
            let ys = Seq.toList (b.EnumerateArray())
            xs.Length = ys.Length && List.forall2 jsonEqual xs ys
        | JsonValueKind.Object, JsonValueKind.Object ->
            let xs = a.EnumerateObject() |> Seq.map (fun p -> p.Name, p.Value) |> Map.ofSeq
            let ys = b.EnumerateObject() |> Seq.map (fun p -> p.Name, p.Value) |> Map.ofSeq

            Set.ofSeq xs.Keys = Set.ofSeq ys.Keys
            && xs |> Map.forall (fun k v -> jsonEqual v ys.[k])
        | _ -> false

    /// Every violation of `value` against `schema` (found in `file`), each with its path.
    let rec errors
        (family: Family)
        (file: string)
        (schema: JsonElement)
        (path: string)
        (value: JsonElement)
        : string list =
        let has (k: string) =
            let mutable v = Unchecked.defaultof<JsonElement>
            if schema.TryGetProperty(k, &v) then Some v else None

        [ match has "$ref" with
          | Some r ->
              let f, target = resolve family file (r.GetString())
              yield! errors family f target path value
          | None -> ()
          match has "type" with
          | Some t ->
              let types =
                  if t.ValueKind = JsonValueKind.Array then
                      [ for x in t.EnumerateArray() -> x.GetString() ]
                  else
                      [ t.GetString() ]

              if not (types |> List.exists (typeMatches value)) then
                  yield sprintf "%s: expected %s, found %A" path (String.Join("|", types)) value.ValueKind
          | None -> ()
          match has "const" with
          | Some c when not (jsonEqual c value) -> yield sprintf "%s: expected the constant %s" path (c.GetRawText())
          | _ -> ()
          match has "enum" with
          | Some e when not (e.EnumerateArray() |> Seq.exists (jsonEqual value)) ->
              yield sprintf "%s: %s is not in the enumeration" path (value.GetRawText())
          | _ -> ()
          if value.ValueKind = JsonValueKind.Number then
              match has "minimum" with
              | Some m when value.GetDouble() < m.GetDouble() -> yield sprintf "%s: below the minimum" path
              | _ -> ()

              match has "maximum" with
              | Some m when value.GetDouble() > m.GetDouble() -> yield sprintf "%s: above the maximum" path
              | _ -> ()
          if value.ValueKind = JsonValueKind.String then
              let s = value.GetString()

              match has "minLength" with
              | Some m when s.Length < m.GetInt32() -> yield sprintf "%s: shorter than %d" path (m.GetInt32())
              | _ -> ()

              // A schema's pattern is ECMA-262, where `$` ends the input; .NET's `$` also matches before a
              // final newline, so a closing `$` is read as `\z` (compute#12 review).
              let ecma (p: string) =
                  if p.EndsWith "$" && not (p.EndsWith "\\$") then
                      p.Substring(0, p.Length - 1) + "\\z"
                  else
                      p

              match has "pattern" with
              | Some p when not (Regex.IsMatch(s, ecma (p.GetString()))) ->
                  yield sprintf "%s: '%s' does not match %s" path s (p.GetString())
              | _ -> ()
          if value.ValueKind = JsonValueKind.Array then
              let items = Seq.toList (value.EnumerateArray())

              match has "minItems" with
              | Some m when items.Length < m.GetInt32() -> yield sprintf "%s: fewer than %d items" path (m.GetInt32())
              | _ -> ()

              match has "items" with
              | Some s ->
                  yield!
                      items
                      |> List.mapi (fun i x -> errors family file s (sprintf "%s[%d]" path i) x)
                      |> List.concat
              | None -> ()
          if value.ValueKind = JsonValueKind.Object then
              let members =
                  value.EnumerateObject() |> Seq.map (fun p -> p.Name, p.Value) |> Seq.toList

              let props = has "properties"

              match has "required" with
              | Some r ->
                  for name in r.EnumerateArray() do
                      if not (members |> List.exists (fun (k, _) -> k = name.GetString())) then
                          yield sprintf "%s: '%s' is required" path (name.GetString())
              | None -> ()

              for k, v in members do
                  let declared =
                      match props with
                      | Some p ->
                          let mutable s = Unchecked.defaultof<JsonElement>
                          if p.TryGetProperty(k, &s) then Some s else None
                      | None -> None

                  match declared, has "additionalProperties" with
                  | Some s, _ -> yield! errors family file s (path + "." + k) v
                  | None, Some a when a.ValueKind = JsonValueKind.False ->
                      yield sprintf "%s: '%s' is not allowed" path k
                  | None, Some a when a.ValueKind = JsonValueKind.Object ->
                      yield! errors family file a (path + "." + k) v
                  | None, _ -> ()
          match has "oneOf" with
          | Some branches ->
              let passing =
                  branches.EnumerateArray()
                  |> Seq.filter (fun b -> List.isEmpty (errors family file b path value))
                  |> Seq.length

              if passing <> 1 then
                  yield sprintf "%s: matches %d of the oneOf branches, not exactly one" path passing
          | None -> () ]

    /// Validate a JSON text against a schema file of the family.
    let validate (family: Family) (schemaFile: string) (text: string) : string list =
        let value = JsonDocument.Parse(text).RootElement
        errors family schemaFile family.Docs.[schemaFile] "$" value

/// The format's rules a schema cannot state (§12.1).
module internal CardRules =

    open Fuaran.Compute.Describe

    let private reserved =
        set
            [ "Malformed"
              "CardInvalid"
              "UnknownArgument"
              "MissingArgument"
              "ArgumentMistyped"
              "ArgumentOutOfRange"
              "ArgumentNotAdmitted"
              "UnknownRole"
              "MissingRole"
              "RoleArity"
              "UnknownColumn"
              "RoleLevelNotAdmitted"
              "FragmentOverBudget"
              "EnvelopeInvalid" ]

    let private slot = Regex(@"\{([^{}]*)\}", RegexOptions.Compiled)

    let private duplicates (names: string list) =
        names |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst

    /// Every breach of §12.1's rules in one card, each a line naming the card.
    let rules (card: MethodCard) : string list =
        let id = card.Identity.Id

        let conditions =
            card.Applicability.Preconditions
            @ card.Signature.Refusals
            @ (match card.Applicability.Choice with
               | Choice.Judgement(_, _, c) -> [ c ]
               | Choice.Mechanical -> [])

        let arguments = card.Signature.Parameters |> List.map _.Name
        let tables = card.Outputs.Tables |> List.map _.Name
        let diagnostics = card.Outputs.Diagnostics |> List.map _.Name
        let slots = Set.ofList (arguments @ tables @ diagnostics)

        [ for n in duplicates (conditions |> List.map _.Name) do
              yield sprintf "%s: the condition name %s is not unique" id n
          for c in conditions do
              if reserved.Contains c.Name then
                  yield sprintf "%s: the condition name %s is reserved" id c.Name
          for n in duplicates (tables @ diagnostics) do
              yield sprintf "%s: the output name %s is not unique" id n
          for n in duplicates arguments do
              yield sprintf "%s: the argument %s is not unique" id n
          for t in card.Interpretation.Say do
              for m in slot.Matches t do
                  if not (slots.Contains m.Groups.[1].Value) then
                      yield sprintf "%s: the say slot {%s} names no argument, diagnostic or table" id m.Groups.[1].Value

              if slot.Replace(t, "") |> Seq.exists Char.IsDigit then
                  yield sprintf "%s: the say template '%s' carries a figure outside a slot" id t
          match card.Identity.Determinism, card.Signature.Seed with
          | Determinism.SeededReplayable, None -> yield sprintf "%s: a seeded card names no seed" id
          | Determinism.SeededReplayable, Some seed ->
              match card.Signature.Parameters |> List.tryFind (fun p -> p.Name = seed) with
              | Some { Type = ParameterType.Integer _
                       Required = true } -> ()
              | _ -> yield sprintf "%s: the seed %s is not a required integer argument" id seed
          | _, Some _ -> yield sprintf "%s: a card that is not seeded names a seed" id
          | _ -> ()
          match card.Identity.Determinism, card.Identity.Exactness with
          | Determinism.Pinned, Some Exactness.HostRounded
          | Determinism.SeededReplayable, Some Exactness.HostRounded ->
              yield sprintf "%s: the determinism claims more than the kernel's exactness" id
          | _ -> () ]

    /// Every alternative that names no card of the set.
    let unresolvedAlternatives (cards: MethodCard list) : string list =
        let ids = cards |> List.map _.Identity.Id |> Set.ofList

        [ for c in cards do
              for a in c.Applicability.Alternatives do
                  if not (ids.Contains a.Method) then
                      yield sprintf "%s: the alternative %s is no card" c.Identity.Id a.Method ]
