module Fuaran.Compute.Tests.PipelineSpecTests

// ---------------------------------------------------------------------------
// Phase 604 (`DECISIONS.md` D83) — this repository certified against the pipeline wire
// specification's corpus, and `Pipeline.hash` held to its laws.
//
// The corpus is resolved by `PipelineSpecCorpus.resolve` and an absent corpus FAILS here: the gate
// claims the certification, so a machine without the specification beside it is red, never green over
// nothing. The certification runs every vector the manifest enumerates, asserts the count run equals
// the count enumerated, and proves once that a mutated document goes red (the specification's
// conventions, §9.3 of its text).
// ---------------------------------------------------------------------------

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Expecto
open Fuaran.Core
open Fuaran.Compute

let private sha256Hex (bytes: byte[]) =
    SHA256.HashData bytes
    |> Array.map (fun b -> b.ToString "x2")
    |> String.concat ""

let private member' (name: string) (v: JVal) : JVal option =
    match v with
    | JObj fields -> fields |> List.tryPick (fun (k, x) -> if k = name then Some x else None)
    | _ -> None

let private str (name: string) (v: JVal) : string =
    match member' name v with
    | Some(JStr s) -> s
    | other -> failwithf "manifest entry has no string member %s (%A)" name other

/// The corpus root, or a failure naming every path tried — never a skip.
let private corpusRoot () : string =
    match PipelineSpecCorpus.resolve () with
    | Ok root -> root
    | Error why -> failtest why

let private manifestOf (root: string) : JVal =
    match Json.parse (File.ReadAllText(Path.Combine(root, "wire-fixtures", "manifest.json"))) with
    | Ok v -> v
    | Error e -> failtestf "the corpus's manifest is not JSON: %A" e

/// The document a manifest entry's file is: its `document` member, which only the `tree` family
/// carries (Phase 668); a pipeline where it is absent.
let private documentOf (entry: JVal) : string =
    match member' "document" entry with
    | Some(JStr d) -> d
    | _ -> "pipeline"

/// Certify ONE vector: `None` when this repository's reader and hash do what the manifest says.
let internal certify
    (refusals: Map<string, PipelineSpecCorpus.ReaderRefusal -> bool>)
    (entry: JVal)
    (bytes: byte[])
    : string option =
    let id = str "id" entry
    let text = Encoding.UTF8.GetString bytes

    // Every digest the reader mints for the document equals the one the manifest records under its name.
    let digestsMatch (r: PipelineSpecCorpus.Reading) =
        r.Digests
        |> List.tryPick (fun (name, minted) ->
            match minted with
            | Ok h when h = str name entry -> None
            | Ok h -> Some(sprintf "%s: %s %s, the manifest records %s" id name h (str name entry))
            | Error e -> Some(sprintf "%s: the %s refused a corpus document: %s" id name e))

    if sha256Hex bytes <> str "sha256" entry then
        Some(sprintf "%s: the file's bytes are not the ones the manifest indexes" id)
    else
        match str "kind" entry, PipelineSpecCorpus.read (documentOf entry) text with
        | ("hash" | "round-trip") as kind, Ok r ->
            if r.Canonical <> text then
                Some(sprintf "%s: re-encoded to different bytes\n  file: %s\n  ours: %s" id text r.Canonical)
            elif kind = "hash" then
                digestsMatch r
            else
                None
        | "accept", Ok r ->
            if r.Canonical <> str "canonical" entry then
                Some(sprintf "%s: read as %s, the manifest records %s" id r.Canonical (str "canonical" entry))
            else
                digestsMatch r
        | "reject", Ok _ -> Some(sprintf "%s: a reject vector was READ" id)
        | "reject", Error e ->
            match refusals.TryFind id with
            | Some refused when refused e -> None
            | Some _ -> Some(sprintf "%s: refused for another reason than %s: %A" id (str "reject" entry) e)
            | None -> Some(sprintf "%s: a reject vector this repository declares no refusal for" id)
        | kind, Error e -> Some(sprintf "%s: a %s vector was refused: %A" id kind e)
        | kind, Ok _ -> Some(sprintf "%s: unknown vector kind %s" id kind)

let private refusals () =
    PipelineSpecCorpus.vectors ()
    |> List.choose (fun v -> v.Refused |> Option.map (fun r -> v.Id, r))
    |> Map.ofList

/// Every `$type` a canonical text carries.
let rec private tags (v: JVal) : string list =
    match v with
    | JObj fields ->
        (fields
         |> List.choose (fun (k, x) ->
             match k, x with
             | "$type", JStr t -> Some t
             | _ -> None))
        @ (fields |> List.collect (snd >> tags))
    | JArr xs -> xs |> List.collect tags
    | _ -> []

let private topTags (text: string) =
    match Json.parse text with
    | Ok(JArr steps) ->
        steps
        |> List.choose (fun s ->
            match member' "$type" s with
            | Some(JStr t) -> Some t
            | _ -> None)
    | _ -> []

let private allTags (text: string) =
    match Json.parse text with
    | Ok v -> tags v
    | Error _ -> []

[<Tests>]
let tests =
    testList
        "Phase 604 - the pipeline wire specification"
        [ testCase "the specification's corpus is present: absent, the gate fails"
          <| fun () ->
              let root = corpusRoot ()

              Expect.isTrue
                  (File.Exists(Path.Combine(root, "PIPELINE_WIRE.md")))
                  "the checkout carries the normative text"

          testCase "an absent corpus is a failure naming the variable and the remedy, never a skip"
          <| fun () ->
              let nowhere =
                  Path.Combine(Path.GetTempPath(), "no-pipeline-specification-" + Guid.NewGuid().ToString "N")

              match PipelineSpecCorpus.resolveWith (Some nowhere) (Snapshots.repoFile "") with
              | Ok r -> failtestf "a directory that does not exist resolved as the corpus: %s" r
              | Error why ->
                  Expect.stringContains why PipelineSpecCorpus.variable "the refusal names the variable"
                  Expect.stringContains why "git clone" "the refusal names the remedy"

          testCase "the committed corpus is exactly what the wire-surface harness emits"
          <| fun () ->
              let fixtures = Path.Combine(corpusRoot (), "wire-fixtures")
              let emitted = PipelineSpecCorpus.emission ()

              let stale =
                  [ for rel, text in emitted do
                        let path = Path.Combine(fixtures, rel)

                        if not (File.Exists path) then
                            yield sprintf "missing: %s" rel
                        elif File.ReadAllText path <> text then
                            yield sprintf "differs: %s" rel ]

              let expected = emitted |> List.map fst |> set

              let orphans =
                  [ for family in PipelineSpecCorpus.familyOrder do
                        let dir = Path.Combine(fixtures, family)

                        if Directory.Exists dir then
                            for f in Directory.GetFiles(dir, "*.json") do
                                let rel = family + "/" + Path.GetFileName f

                                if not (expected.Contains rel) then
                                    yield sprintf "not emitted: %s" rel ]

              Expect.isEmpty
                  (stale @ orphans)
                  (sprintf
                      "the specification's corpus is not this repository's emission. A Transform or ColExpr change lands in the codec, the text, the schemas, the corpus and the manifest in ONE change-set (D83): regenerate with\n  dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-pipeline-corpus <specification root>\nthen update PIPELINE_WIRE.md and the schema to match.\n%s"
                      (String.concat "\n" (stale @ orphans)))

          testCase "every vector the manifest enumerates certifies, and the count run is the count enumerated"
          <| fun () ->
              let root = corpusRoot ()
              let manifest = manifestOf root
              let refusals = refusals ()

              let entries =
                  match member' "vectors" manifest with
                  | Some(JArr xs) -> xs
                  | _ -> failtest "the manifest has no vectors"

              let mutable ran = 0

              let failures =
                  [ for e in entries do
                        let bytes = File.ReadAllBytes(Path.Combine(root, "wire-fixtures", str "file" e))

                        ran <- ran + 1

                        match certify refusals e bytes with
                        | Some f -> yield f
                        | None -> () ]

              Expect.isEmpty failures (String.concat "\n" failures)
              Expect.equal ran entries.Length "every enumerated vector ran"
              Expect.isGreaterThan ran 0 "the manifest enumerates vectors"

              Expect.equal
                  (str "hashAlgorithm" manifest)
                  Pipeline.hashAlgorithm
                  "the corpus mints under this repository's identifier"

          testCase "a mutated document makes the certification go red"
          <| fun () ->
              let root = corpusRoot ()

              let entries =
                  match member' "vectors" (manifestOf root) with
                  | Some(JArr xs) -> xs
                  | _ -> failtest "the manifest has no vectors"

              let hashEntry = entries |> List.find (fun e -> str "kind" e = "hash")

              let bytes =
                  File.ReadAllBytes(Path.Combine(root, "wire-fixtures", str "file" hashEntry))

              Expect.isNone (certify (refusals ()) hashEntry bytes) "the unmutated vector certifies"

              // The same document with one member renamed, and re-indexed so only the content can fail.
              let mutated =
                  Encoding.UTF8.GetBytes((Encoding.UTF8.GetString bytes).Replace("\"$type\"", "\"$tyqe\""))

              let reindexed =
                  match hashEntry with
                  | JObj fields ->
                      JObj(
                          fields
                          |> List.map (fun (k, v) -> if k = "sha256" then k, JStr(sha256Hex mutated) else k, v)
                      )
                  | other -> other

              Expect.isSome (certify (refusals ()) reindexed mutated) "a mutated document goes red"

              // And a reject vector that a reader READ would go red too.
              let rejectEntry = entries |> List.find (fun e -> str "kind" e = "reject")
              let readable = Encoding.UTF8.GetBytes """[{"$type":"distinct"}]"""

              let asReject =
                  match rejectEntry with
                  | JObj fields ->
                      JObj(
                          fields
                          |> List.map (fun (k, v) -> if k = "sha256" then k, JStr(sha256Hex readable) else k, v)
                      )
                  | other -> other

              Expect.isSome (certify (refusals ()) asReject readable) "a reject vector that reads goes red"

          testCase "Pipeline.hash is the content address of the incremental state's pipeline key"
          <| fun () ->
              for id, p in PipelineHashSample.pipelines do
                  match Pipeline.hash p with
                  | Ok h -> Expect.equal h ("sha256:" + IncrementalCodec.pipelineHash p) id
                  | Error _ -> ()

          testCase "a pipeline with no canonical bytes has no hash"
          <| fun () ->
              let refused =
                  PipelineHashSample.pipelines
                  |> List.filter (fun (id, _) -> id.StartsWith "refused-")

              Expect.equal refused.Length 3 "the three refused samples"

              for id, p in refused do
                  Expect.isError (Pipeline.hash p) id

          testCase "two spellings of one pipeline mint one hash; two pipelines mint two"
          <| fun () ->
              for v in PipelineSpecCorpus.acceptVectors () do
                  match DataFrameCodec.decodePipeline v.Text with
                  | Ok p ->
                      let canonical = DataFrameCodec.encodePipeline p

                      match DataFrameCodec.decodePipeline canonical with
                      | Ok q -> Expect.equal (Pipeline.hash p) (Pipeline.hash q) v.Id
                      | Error e -> failtestf "%s: the canonical text does not read back: %A" v.Id e
                  | Error e -> failtestf "%s: an accept vector was refused: %A" v.Id e

              let hashes =
                  PipelineHashSample.pipelines
                  |> List.choose (fun (_, p) -> Pipeline.hash p |> Result.toOption)

              Expect.equal (List.distinct hashes).Length hashes.Length "distinct samples, distinct hashes"

          testCase "the declared pipelines reach every step kind and every expression kind the harness reaches"
          <| fun () ->
              let harness = PipelineSpecCorpus.harnessVectors ()

              let stepTags =
                  harness
                  |> List.filter (fun v -> v.Family = "step")
                  |> List.collect (fun v -> topTags v.Text)
                  |> set

              let exprTags =
                  harness
                  |> List.filter (fun v -> v.Family = "expr")
                  |> List.collect (fun v -> allTags v.Text)
                  |> set

              let sampled =
                  PipelineHashSample.pipelines
                  |> List.choose (fun (_, p) -> Pipeline.canonicalText p |> Result.toOption)
                  |> List.collect allTags
                  |> set

              Expect.isEmpty
                  (Set.difference (Set.union stepTags exprTags) sampled)
                  "every step and expression kind is in the declared sample the node leg hashes"

          // ---- Phase 668: the tree family ----------------------------------------------------------

          testCase "every corpus pipeline, lifted to a tree and lowered, keeps its Pipeline.hash"
          <| fun () ->
              let entries =
                  match member' "vectors" (manifestOf (corpusRoot ())) with
                  | Some(JArr xs) -> xs
                  | _ -> failtest "the manifest has no vectors"

              let pipelines =
                  entries
                  |> List.filter (fun e -> documentOf e = "pipeline")
                  |> List.choose (fun e ->
                      match str "kind" e with
                      | "hash" ->
                          Some(
                              str "id" e,
                              File.ReadAllText(Path.Combine(corpusRoot (), "wire-fixtures", str "file" e)),
                              str "digest" e
                          )
                      | "accept" -> Some(str "id" e, str "canonical" e, str "digest" e)
                      | _ -> None)

              Expect.isGreaterThan pipelines.Length 0 "the corpus carries pipelines"

              for id, text, digest in pipelines do
                  match DataFrameCodec.decodePipeline text with
                  | Ok p ->
                      let tree = PipelineTree.lift p
                      Expect.equal (Pipeline.hash (PipelineTree.lower tree)) (Ok digest) id
                      Expect.equal ("sha256:" + PipelineTree.pipelineHash tree) digest id
                  | Error e -> failtestf "%s: a corpus pipeline does not read: %A" id e

          testCase "node ids are in a tree's content address and not in its pipeline hash"
          <| fun () ->
              let trees =
                  PipelineSpecCorpus.treeVectors ()
                  |> List.filter (fun v -> v.Document = "tree" && v.Kind = "hash")

              Expect.isGreaterThan trees.Length 1 "the tree family carries trees"

              for v in trees do
                  match PipelineTreeWire.decode v.Text with
                  | Ok t when not t.Children.IsEmpty ->
                      let renamed =
                          { t with
                              Children = t.Children |> List.map (fun n -> { n with Id = "renamed-" + n.Id }) }

                      Expect.equal
                          (PipelineTree.pipelineHash renamed)
                          (PipelineTree.pipelineHash t)
                          (v.Id + ": renaming ids keeps the pipeline hash")

                      Expect.notEqual
                          (PipelineTree.contentAddress renamed)
                          (PipelineTree.contentAddress t)
                          (v.Id + ": renaming ids moves the content address")
                  | Ok _ -> ()
                  | Error e -> failtestf "%s: a tree vector does not read: %s" v.Id e

          testCase "a tree whose id moved makes the certification go red, and a tree reject vector that reads does too"
          <| fun () ->
              let root = corpusRoot ()

              let entries =
                  match member' "vectors" (manifestOf root) with
                  | Some(JArr xs) -> xs
                  | _ -> failtest "the manifest has no vectors"

              let reindex (entry: JVal) (bytes: byte[]) =
                  match entry with
                  | JObj fields ->
                      JObj(
                          fields
                          |> List.map (fun (k, v) -> if k = "sha256" then k, JStr(sha256Hex bytes) else k, v)
                      )
                  | other -> other

              let treeEntry =
                  entries |> List.find (fun e -> documentOf e = "tree" && str "kind" e = "hash")

              let bytes =
                  File.ReadAllBytes(Path.Combine(root, "wire-fixtures", str "file" treeEntry))

              Expect.isNone (certify (refusals ()) treeEntry bytes) "the unmutated tree certifies"

              // One step id changed: still a canonical tree, so only the content address can fail.
              let text = Encoding.UTF8.GetString bytes
              let at = text.IndexOf "\"id\":\"" + 6

              let mutated =
                  Encoding.UTF8.GetBytes(text.Substring(0, at) + "x" + text.Substring at)

              Expect.isSome (certify (refusals ()) (reindex treeEntry mutated) mutated) "a moved id goes red"

              let rejectEntry =
                  entries |> List.find (fun e -> documentOf e = "tree" && str "kind" e = "reject")

              let readable =
                  Encoding.UTF8.GetBytes """{"$type":"pipeline","children":[],"id":"pipeline"}"""

              Expect.isSome
                  (certify (refusals ()) (reindex rejectEntry readable) readable)
                  "a tree reject vector that reads goes red" ]
