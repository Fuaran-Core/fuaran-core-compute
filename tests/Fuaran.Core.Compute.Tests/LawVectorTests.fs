module Fuaran.Compute.Tests.LawVectorTests

open System
open System.IO
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.Compute.Tests.LawVectorFile

// ---------------------------------------------------------------------------
//  The exported `transformLaws` reference vectors, checked from both ends.
//
//  `LawVectorExport` renders them; nothing here writes into the shared corpus.
//  Emitting is an explicit command (`--emit-laws <dir>`), because the corpus is
//  a separate repository and a suite that wrote into it on every run would
//  dirty a shared clone.
//
//  Three claims, and the order matters:
//
//   1. The sample IS one the law certifies. The export publishes the answers
//      `transformLaws` compares a host against, so a sample the law would not
//      pass must never reach the corpus. The law is run here over the exact
//      generator and seed the file declares.
//   2. Every vector is CONSUMABLE and TRUE. Each is decoded back through the
//      public wire codecs — the ones a host has — evaluated with the reference,
//      and its recorded answer checked. This is the leg that would catch a
//      perturbed `expected`, and it names the vector.
//   3. The committed file is CURRENT. When the corpus is checked out beside
//      this repository, the bytes it holds must be the bytes the emitter
//      renders now; otherwise a kit change silently leaves the corpus
//      describing an evaluator that no longer exists.
// ---------------------------------------------------------------------------

/// One parsed vector, reduced to the five things a check reads.
type private ParsedVector =
    {
        Id: string
        Pipeline: string
        Source: string
        Verdict: string
        Table: string option
        /// Phase 557: the per-column ulp bound of the host-rounded output columns, empty where the
        /// vector carries no `tolerance` member.
        Tolerance: (string * int) list
        /// Phase 572 (D45): the refusal class an `error` vector names, `None` where it names none.
        Error: string option
    }

let private parseVectors (json: string) : Result<ParsedVector list, string> =
    match Json.parse json with
    | Error m -> Error("the vector file did not parse: " + m)
    | Ok doc ->
        match field "vectors" doc with
        | Some(JArr items) ->
            // Phase 321: the evalPipeline vectors only; the `columnOp` and `delta` kinds after them
            // are read by `parseWireVectors`.
            let parsed =
                items
                |> List.filter (fun v -> str "case" v = Some "evalPipeline")
                |> List.map (fun v ->
                    match str "id" v, field "input" v, field "expected" v with
                    | Some id, Some input, Some expected ->
                        match str "pipeline" input, str "source" input, str "verdict" expected with
                        | Some p, Some s, Some verdict ->
                            Ok
                                { Id = id
                                  Pipeline = p
                                  Source = s
                                  Verdict = verdict
                                  Table = str "table" expected
                                  Tolerance = VectorTolerance.ofExpected expected
                                  Error = str "error" expected }
                        | _ -> Error("vector " + id + ": input.pipeline / input.source / expected.verdict missing")
                    | _ -> Error "a vector is missing id / input / expected")

            match
                parsed
                |> List.tryPick (function
                    | Error m -> Some m
                    | Ok _ -> None)
            with
            | Some m -> Error m
            | None ->
                Ok
                    [ for p in parsed do
                          match p with
                          | Ok v -> yield v
                          | Error _ -> () ]
        | _ -> Error "the vector file carries no `vectors` array"

/// Run one parsed vector the way a host would: decode both halves with the public codecs,
/// evaluate with the reference, and report what disagreed with the recorded answer.
let private checkVector (v: ParsedVector) : string option =
    match DataFrameCodec.decodePipeline v.Pipeline, ColumnCodec.decode v.Source with
    | Error e, _ -> Some(sprintf "%s: input.pipeline did not decode (%s)" v.Id (ColumnCodec.errorString e))
    | _, Error e -> Some(sprintf "%s: input.source did not decode (%s)" v.Id (ColumnCodec.errorString e))
    | Ok pipeline, Ok src ->
        match src with
        | Embedded table ->
            match DataFrame.evalPipeline pipeline table, v.Verdict, v.Table with
            | Ok t, "ok", Some expected ->
                // Phase 559 (D44): as a certifying host compares — the vector's own tolerance on its
                // host-rounded columns, byte for byte everywhere else — because the file was emitted
                // on one host and this check runs on every host CI has.
                let actual = ColumnCodec.encode (Embedded t)

                match VectorTolerance.tableAgrees v.Tolerance expected actual with
                | None -> None
                | Some why ->
                    Some(
                        sprintf
                            "%s: %s — the reference answered\n  %s\nbut the vector records\n  %s"
                            v.Id
                            why
                            actual
                            expected
                    )
            | Ok t, "ok", None -> Some(sprintf "%s: an `ok` vector carries no expected table (reference: %A)" v.Id t)
            | Ok _, verdict, _ ->
                Some(sprintf "%s: the reference evaluated the pipeline, but the vector says `%s`" v.Id verdict)
            | Error e, "error", _ ->
                // Phase 572 (D45): where the vector names the class, the refusal must be that class.
                match v.Error with
                | Some named when named <> LawVectorFile.errorClass e ->
                    Some(
                        sprintf
                            "%s: the reference refused with %s, but the vector names %s"
                            v.Id
                            (LawVectorFile.errorClass e)
                            named
                    )
                | _ -> None
            | Error e, verdict, _ ->
                Some(sprintf "%s: the reference refused the pipeline (%A), but the vector says `%s`" v.Id e verdict)
        | other -> Some(sprintf "%s: input.source is not an embedded table (%A)" v.Id other)

// ---------------------------------------------------------------------------
//  Phase 321 — the columnar op and delta wire vectors, read and checked as a host would.
// ---------------------------------------------------------------------------

/// One `columnOp`, `delta` or (Phase 744) `listParams` vector: its case, its id, and its input and
/// expected members.
type private WireVector =
    { Id: string
      Case: string
      Input: JVal
      Expected: JVal }

let private parseWireVectors (json: string) : Result<WireVector list, string> =
    match Json.parse json with
    | Error m -> Error("the vector file did not parse: " + m)
    | Ok doc ->
        match field "vectors" doc with
        | Some(JArr items) ->
            Ok
                [ for v in items do
                      match str "case" v, str "id" v, field "input" v, field "expected" v with
                      | Some("columnOp" | "delta" | "listParams" as case), Some id, Some input, Some expected ->
                          yield
                              { Id = id
                                Case = case
                                Input = input
                                Expected = expected }
                      | _ -> () ]
        | _ -> Error "the vector file carries no `vectors` array"

let private embedded (what: string) (v: WireVector) (wire: string option) : Result<Table, string> =
    match wire with
    | None -> Error(sprintf "%s: input.%s missing" v.Id what)
    | Some w ->
        match ColumnCodec.decode w with
        | Ok(Embedded t) -> Ok t
        | Ok other -> Error(sprintf "%s: input.%s is not an embedded table (%A)" v.Id what other)
        | Error e -> Error(sprintf "%s: input.%s did not decode (%s)" v.Id what (ColumnCodec.errorString e))

/// Run one wire vector the way a host would, through the public codecs, and report what disagreed.
let private checkWireVector (v: WireVector) : string option =
    let disagree what (actual: string) (expected: string option) =
        if Some actual = expected then
            None
        else
            Some(sprintf "%s: the reference answered %s\n  %s\nbut the vector records\n  %A" v.Id what actual expected)

    match v.Case with
    | "columnOp" ->
        match embedded "source" v (str "source" v.Input), str "op" v.Input with
        | Error m, _ -> Some m
        | _, None -> Some(v.Id + ": input.op missing")
        | Ok source, Some opWire ->
            match ColumnOps.decode opWire with
            | Error m -> Some(sprintf "%s: input.op did not decode (%s)" v.Id m)
            | Ok op ->
                match disagree "the op" (ColumnOps.encode op) (str "op" v.Expected) with
                | Some m -> Some m
                | None ->
                    match ColumnOps.apply op source, str "verdict" v.Expected with
                    | Ok t, Some "ok" -> disagree "the table" (ColumnCodec.encode (Embedded t)) (str "table" v.Expected)
                    | Error _, Some "error" -> None
                    | r, verdict -> Some(sprintf "%s: the reference answered %A, the vector says %A" v.Id r verdict)
    // Phase 744: bind, compare the census and the substituted pipeline, then evaluate.
    | "listParams" ->
        match embedded "source" v (str "source" v.Input), str "pipeline" v.Input, listBindings v.Input with
        | Error m, _, _ -> Some m
        | _, _, Error m -> Some(v.Id + ": " + m)
        | _, None, _ -> Some(v.Id + ": input.pipeline missing")
        | Ok source, Some wire, Ok bindings ->
            match DataFrameCodec.decodePipeline wire with
            | Error e -> Some(sprintf "%s: input.pipeline did not decode (%s)" v.Id (ColumnCodec.errorString e))
            | Ok pipeline ->
                let bound = Transform.substituteListParams (Map.ofList bindings) pipeline
                let names = Transform.paramsOf pipeline

                match field "params" v.Expected with
                | Some(JArr recorded) when recorded = (names |> List.map JStr) ->
                    match
                        disagree
                            "the substituted pipeline"
                            (DataFrameCodec.encodePipeline bound)
                            (str "pipeline" v.Expected)
                    with
                    | Some m -> Some m
                    | None ->
                        match DataFrame.evalPipeline bound source, str "verdict" v.Expected with
                        | Ok t, Some "ok" ->
                            disagree "the table" (ColumnCodec.encode (Embedded t)) (str "table" v.Expected)
                        | Error e, Some "error" ->
                            disagree "the refusal" (LawVectorFile.errorClass e) (str "error" v.Expected)
                        | r, verdict -> Some(sprintf "%s: the reference answered %A, the vector says %A" v.Id r verdict)
                | other -> Some(sprintf "%s: paramsOf is %A, the vector records %A" v.Id names other)
    | _ ->
        match
            embedded "before" v (str "before" v.Input), embedded "after" v (str "after" v.Input), str "key" v.Input
        with
        | Error m, _, _
        | _, Error m, _ -> Some m
        | _, _, None -> Some(v.Id + ": input.key missing")
        | Ok before, Ok after, Some key ->
            match Delta.diff (RowIdentity.byColumn key) before after with
            | Error e -> Some(sprintf "%s: the reference refused the diff (%A)" v.Id e)
            | Ok d -> disagree "the delta" (DeltaCodec.encode d) (str "delta" v.Expected)

// ---------------------------------------------------------------------------
//  Phase 216 — the corpus copy's TWO readings, told apart.
// ---------------------------------------------------------------------------
//  `kitVersion` is DERIVED from `<Version>`, so a version move restales the corpus copy without
//  any vector changing. That is a different fact from the copy describing an evaluator this kit no
//  longer is, and until this phase both arrived as one sentence — "the corpus copy is STALE" — in
//  a run belonging to somebody else.
//
//   * STAMP ONLY. The vectors are byte-identical and only the derived stamp differs. Nothing about
//     what a host certifies has changed; the two repositories are out of lockstep and the remedy is
//     the re-stamp. This is the common case and the one a version move causes every single time.
//   * THE VECTORS DIFFER. The copy records answers this kit's reference evaluator no longer gives,
//     or carries vectors it no longer renders. The five hosts certify against that copy, so what is
//     published is an oracle nobody checked.
//
//  Both are reported here and both are fatal where the leg is asked for; they are never reported as
//  the same thing. The classification is deliberately the REGISTRY's equality (`fingerprint`,
//  the copy registry's check) REFINED rather than a second notion of freshness beside it: a reading is
//  taken only once the fingerprints have already disagreed, and it is taken from the registry's own
//  normalisation, which is why the function below is that one and not a copy of it.

/// The rendered member carrying the derived stamp.
[<Literal>]
let private stampMember = "kitVersion"

let private emitHere =
    "dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-laws"

let private emitCopy =
    "dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-laws <corpus dir>"

/// The registry's own normalisation, not a second one beside it: `OwnedConformance.fingerprint` IS
/// `String.concat "\n"` of these lines, so the reading below refines the equality
/// the copy registry applies rather than inventing a neighbouring one that could drift from it.
let private fingerprintLines = OwnedConformance.fingerprintLines

// Ordinal throughout, for the reason `OwnedConformance.fingerprintLines` records: the
// culture-sensitive overload of `StartsWith` is not the question anyone means to ask of a
// rendered JSON member.
let private isStampLine (line: string) =
    line.TrimStart().StartsWith("\"" + stampMember + "\"", StringComparison.Ordinal)

/// The stamp as the file itself declares it — read back through the parser rather than off the
/// line, so a report never quotes a version the document does not actually carry.
let private stampOf (text: string) : string option =
    match Json.parse text with
    | Ok doc -> str stampMember doc
    | Error _ -> None

/// A readable window onto one long line, centred on `col`. Centred rather than truncated because
/// a vector line is a whole wire string: two of them shown from the left look identical for a
/// hundred characters and the reader learns nothing about where they parted.
let private window (col: int) (line: string) : string =
    let start = max 0 (col - 40)
    let len = min 110 (line.Length - start)

    (if start > 0 then "… " else "")
    + line.Substring(start, len)
    + (if start + len < line.Length then " …" else "")

/// The first character position at which two lines part.
let private firstDivergence (a: string) (b: string) : int =
    let shared = min a.Length b.Length

    match Seq.tryFindIndex (fun i -> a[i] <> b[i]) (seq { 0 .. shared - 1 }) with
    | Some i -> i
    | None -> shared

/// What the corpus copy is, relative to what this kit renders now.
type private CopyReading =
    /// The registry's equality holds: nothing to say.
    | Fresh
    /// The corpus is there and carries no copy at all.
    | CopyMissing
    /// Byte-identical vectors; the derived stamp alone differs.
    | StampOnly of copyStamp: string * kitStamp: string
    /// A content divergence, with what was seen.
    | VectorsDiffer of detail: string

let private classify (copyText: string) (kitText: string) : CopyReading =
    let copy = fingerprintLines copyText
    let kit = fingerprintLines kitText

    if copy = kit then
        Fresh
    elif copy.Length <> kit.Length then
        VectorsDiffer(
            sprintf
                "the two files are different LENGTHS — the corpus copy has %d lines, this kit renders %d"
                copy.Length
                kit.Length
        )
    else
        let differing =
            [ for i in 0 .. copy.Length - 1 do
                  if copy[i] <> kit[i] then
                      yield i ]

        if differing |> List.forall (fun i -> isStampLine copy[i] && isStampLine kit[i]) then
            // Every differing line is the stamp's. Read both stamps back through the parser; a
            // document whose stamp cannot be read is not the lockstep case, whatever its lines say.
            match stampOf copyText, stampOf kitText with
            | Some c, Some k when c <> k -> StampOnly(c, k)
            | _ ->
                VectorsDiffer(
                    sprintf
                        "only the %s line differs, but the stamp could not be read back from both documents — treated as a content divergence rather than as the derived-lockstep case"
                        stampMember
                )
        else
            let first = List.head differing
            let col = firstDivergence copy[first] kit[first]

            VectorsDiffer(
                sprintf
                    "%d of %d lines differ; the first is line %d, which parts at character %d —\n    corpus copy: %s\n    this kit:    %s"
                    (List.length differing)
                    copy.Length
                    (first + 1)
                    (col + 1)
                    (window col copy[first])
                    (window col kit[first])
            )

let private banner (heading: string) (body: string list) : string =
    let rule = String.replicate 78 "="

    String.concat
        "\n"
        ([ ""; rule; "  " + heading; rule ]
         @ [ for l in body -> "  " + l ]
         @ [ rule; "" ])

/// What the reading says out loud, or `None` when there is nothing to say. `fatal` changes only
/// the last line: the finding, the two stamps and the two commands are the same text either way,
/// so a local run and a CI run are read the same way by the same person.
let private describe (copyPath: string) (fatal: bool) (reading: CopyReading) : string option =
    let fatality =
        if fatal then
            [ sprintf
                  "FATAL: %s is set, so this fails the run — as it does in CI, on every push."
                  SiblingCorpus.askVariable ]
        else
            [ sprintf
                  "Not fatal here — %s is unset, so this is REPORTED and the run continues."
                  SiblingCorpus.askVariable
              "It IS fatal in CI. You are reading this now so that it is not read there instead." ]

    let bothCommands =
        [ "Re-emit BOTH halves, in the same sitting:"
          "    " + emitHere
          "        — this repository's conformance/, which the default suite certifies"
          "    " + emitCopy
          "        — the corpus copy; then commit AND PUSH it, in that separate public repository" ]

    match reading with
    | Fresh -> None
    | CopyMissing ->
        Some(
            banner
                (sprintf "CORPUS COPY MISSING — %s is not published there" LawVectorExport.transformFileName)
                ([ sprintf "expected at  %s" copyPath
                   ""
                   sprintf
                       "The corpus is present but carries no copy of this file, so the %s hosts have nothing to"
                       LawVectorExport.familyDirName
                   "certify against. This is not the stamp being behind; there is no copy at all."
                   "" ]
                 @ bothCommands
                 @ [ "" ]
                 @ fatality)
        )
    | StampOnly(copyStamp, kitStamp) ->
        Some(
            banner
                (sprintf "CORPUS COPY STALE — the %s STAMP ONLY (the derived-lockstep case)" stampMember)
                ([ sprintf "copy             %s" copyPath
                   sprintf "its %s   %s" stampMember copyStamp
                   sprintf "this kit renders %s" kitStamp
                   ""
                   sprintf
                       "Every vector is IDENTICAL. `%s` is DERIVED from <Version>, so a version move restales"
                       stampMember
                   "this copy every single time — in a repository this gate cannot write to, which is why"
                   "nothing used to go red for it here."
                   "" ]
                 @ bothCommands
                 @ [ ""
                     "(`copies.json` at this repository's root names the same command, and"
                     " the copy registry names this file on its next sweep.)"
                     "" ]
                 @ fatality)
        )
    | VectorsDiffer detail ->
        Some(
            banner
                "CORPUS COPY STALE — the VECTORS DIFFER (a content divergence, not the stamp)"
                ([ sprintf "copy  %s" copyPath
                   ""
                   detail
                   ""
                   "This is NOT the derived stamp. The published copy records answers this kit's reference"
                   "evaluator no longer gives, or carries vectors it no longer renders — and the hosts"
                   "certify against that copy, so what is published is an oracle nobody checked."
                   "" ]
                 @ bothCommands
                 @ [ "" ]
                 @ fatality)
        )

let private announce (text: string) (fatal: bool) =
    printfn "%s" text
    Console.Out.Flush()

    if fatal then
        failtest text

/// Phase 559 (D44): is the committed file this host's render up to the tolerance its vectors
/// declare? The file was emitted on ONE host, and a host whose libm rounds a transcendental an ulp
/// apart renders that ulp, so the freshness question across hosts is the certifying host's question.
/// Strict everywhere else: the two have the same lines, and each line that differs is one vector
/// carrying `expected.tolerance` whose every member but the recorded table is identical and whose
/// tables agree under `VectorTolerance.tableAgrees`.
let private agreesWithinTolerance (committed: string) (rendered: string) : bool =
    let without (name: string) (el: JVal) =
        match el with
        | JObj ms -> JObj(ms |> List.filter (fun (k, _) -> k <> name))
        | other -> other

    // One vector per line, as the corpus writer lays the file out; the separator is not the vector's.
    let vectorOf (line: string) =
        match Json.parse (line.Trim().TrimEnd(',')) with
        | Ok(JObj _ as v) -> Some v
        | _ -> None

    let linesAgree (c: string) (r: string) =
        c = r
        || (match vectorOf c, vectorOf r with
            | Some cv, Some rv ->
                match
                    field "expected" cv, field "expected" rv, (c.TrimEnd().EndsWith ",") = (r.TrimEnd().EndsWith ",")
                with
                | Some ce, Some re, true ->
                    let tolerance = VectorTolerance.ofExpected ce

                    not (List.isEmpty tolerance)
                    && without "expected" cv = without "expected" rv
                    && without "table" ce = without "table" re
                    && (match str "table" ce, str "table" re with
                        | Some ct, Some rt -> Option.isNone (VectorTolerance.tableAgrees tolerance ct rt)
                        | _ -> false)
                | _ -> false
            | _ -> false)

    let cs = fingerprintLines committed
    let rs = fingerprintLines rendered
    cs.Length = rs.Length && Array.forall2 linesAgree cs rs

/// A double moved `k` representable steps (Phase 559's go-red): up for a positive `k`, down for a
/// negative one.
let rec private nudgeUlps (k: int) (x: float) : float =
    if k = 0 then x
    elif k > 0 then nudgeUlps (k - 1) (Math.BitIncrement x)
    else nudgeUlps (k + 1) (Math.BitDecrement x)

/// A recorded table wire with the cells of one column mapped (each beside its row index), re-encoded
/// canonically — the perturbations Phase 559's go-red makes.
let private perturbedColumn (wire: string) (name: string) (f: int -> Cell -> Cell) : string =
    match ColumnCodec.decode wire with
    | Ok(Embedded table) ->
        let columns =
            table.Columns
            |> List.map (fun c ->
                if c.Name = name then
                    match Column.ofCells c.Name c.Type (Column.toCells c |> List.mapi f) with
                    | Ok c' -> c'
                    | Error e -> failtestf "the perturbed column did not build: %A" e
                else
                    c)

        ColumnCodec.encode (Embedded { table with Columns = columns })
    | other -> failtestf "the recorded table did not decode: %A" other

/// A committed file held to the text its exporter renders, through the substrate's one freshness
/// reading (`CorpusFile.firstDifference`): red naming the first line that differs, and the re-emit.
/// Phase 559: a difference confined to host-rounded columns within their declared bound is not
/// staleness (`agreesWithinTolerance`).
let private expectFresh (committed: string) (rendered: string) (what: string) =
    match CorpusFile.firstDifference committed rendered with
    | None -> ()
    | Some _ when agreesWithinTolerance committed rendered -> ()
    | Some d ->
        let shown (line: string option) =
            defaultArg (Option.map (sprintf "%A") line) "(past the end)"

        failtestf
            "%s — line %d is %s committed and %s rendered; re-run `%s` (no argument) and commit conformance/"
            what
            d.Line
            (shown d.Committed)
            (shown d.Rendered)
            emitHere

/// The refused vectors whose id starts with `prefix`, each held to one row and one derive of one
/// expression, so that a host has nothing else in it to refuse. `columnsRead` says how many columns
/// the expected expression reads, and `None` for any other expression.
let private singleRefusals
    (prefix: string)
    (columnsRead: ColExpr -> int option)
    (vectors: ParsedVector list)
    : ParsedVector list =
    let refused =
        vectors
        |> List.filter (fun v -> v.Id.StartsWith(prefix, StringComparison.Ordinal))

    for v in refused do
        Expect.equal v.Verdict "error" (v.Id + " is refused")

        match ColumnCodec.decode v.Source, DataFrameCodec.decodePipeline v.Pipeline with
        | Ok(Embedded t), Ok [ Derive(_, e) ] ->
            match columnsRead e with
            | Some n ->
                Expect.equal
                    (t.Columns |> List.map Column.length)
                    (List.replicate n 1)
                    (v.Id + " is one row of the columns it reads")
            | None -> failtestf "%s is another expression: %A" v.Id e
        | other -> failtestf "%s is not one derive over an embedded table: %A" v.Id other

    refused

/// The ids of the vectors the reference refuses with the class `name`, which the file does not say.
let private idsOfClass (name: string) (vectors: ParsedVector list) : string list =
    vectors
    |> List.filter (fun v -> (checkVector { v with Error = Some name }).IsNone)
    |> List.map _.Id

/// The cells of one column of an embedded table's wire.
let private cells (name: string) (wire: string) : Cell list =
    match ColumnCodec.decode wire with
    | Ok(Embedded t) -> t.Columns |> List.find (fun c -> c.Name = name) |> Column.toCells
    | other -> failtestf "not an embedded table: %A" other

/// Text ordered by whole character, the order a host whose text is code points falls into. It parts
/// from the order by UTF-16 unit where a character above U+FFFF meets one from U+E000 to U+FFFF.
let private byCodePoint (a: string) (b: string) : int =
    let characters (s: string) =
        [ for r in s.EnumerateRunes() -> r.Value ]

    compare (characters a) (characters b)

[<Tests>]
let tests =
    testList
        "LawVectors"
        [

          testCase "the exported sample is one transformLaws certifies"
          <| fun _ ->
              // The file publishes the answers the law compares a host against, so publishing a
              // sample the law itself would not pass would be publishing an oracle nobody checked.
              let results =
                  Conformance.transformLaws
                      DataFrame.evalPipeline
                      (LawVectorExport.lawGen ())
                      LawVectorExport.seed
                      LawVectorExport.iterations

              for r in results do
                  Expect.isTrue r.Passed (sprintf "%s: %A" r.Law r.Counterexample)

          testCase "every rendered vector decodes with the public codecs and records what the reference answered"
          <| fun _ ->
              // The leg that makes the file an oracle rather than a blob: it is read back exactly
              // as a host reads it — `decodePipeline` + `ColumnCodec.decode`, no private access —
              // and the recorded answer is recomputed rather than trusted.
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  Expect.equal (List.length vectors) LawVectorExport.iterations "one vector per declared iteration"

                  let failures = vectors |> List.choose checkVector
                  Expect.isEmpty failures (sprintf "%A" failures)

          testCase "the rendered vectors reach every declared shape, and both verdicts"
          <| fun _ ->
              // A corpus artefact that silently stopped carrying a shape would leave a host
              // certifying less than the file's description claims — the adequacy lesson applied to
              // an exported sample.
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  for shape in LawVectorExport.shapeNames do
                      Expect.isTrue
                          (vectors |> List.exists (fun v -> v.Id.EndsWith shape))
                          (sprintf "no vector was rendered for the `%s` shape" shape)

                  Expect.isTrue (vectors |> List.exists (fun v -> v.Verdict = "ok")) "an accepted pipeline was rendered"

          // ---- Phase 572 (D45): the int32 band, pinned on Add, Sub, Mul and integer Pow ----
          testCase
              "every overflow vector past the int32 band names OverflowError, every in-band neighbour is answered, and no other vector names a refusal"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let overflow = vectors |> List.filter (fun v -> v.Id.Contains "-overflow-")

                  for op in [ "add"; "sub"; "mul"; "pow" ] do
                      for suffix in [ "above-refused"; "below-refused"; "in-band" ] do
                          Expect.isTrue
                              (overflow
                               |> List.exists (fun v -> v.Id.EndsWith(sprintf "-overflow-%s-%s" op suffix)))
                              (sprintf "no %s %s vector was rendered" op suffix)

                  for v in overflow do
                      if v.Id.EndsWith "-refused" then
                          Expect.equal
                              (v.Verdict, v.Error)
                              ("error", Some "OverflowError")
                              (v.Id + " names the overflow")
                      else
                          Expect.equal (v.Verdict, v.Error) ("ok", None) (v.Id + " is answered")

                  // A refusal outside the named families stays unnamed (D45 item 3, D46).
                  for v in vectors do
                      let shape = v.Id.Substring(v.Id.IndexOf('-', v.Id.IndexOf('-') + 1) + 1)

                      if not (LawVectorExport.namesRefusals shape) then
                          Expect.isNone v.Error (v.Id + " names no refusal class")

                  // The in-band neighbours reach the edges themselves, so a refusal one short of the
                  // band's edge is as red as a wrap past it.
                  for op in [ "add"; "sub"; "mul"; "pow" ] do
                      let v =
                          overflow
                          |> List.find (fun v -> v.Id.EndsWith(sprintf "-overflow-%s-in-band" op))

                      let table = Option.get v.Table

                      Expect.stringContains table (string System.Int32.MinValue) (v.Id + " reaches the lower edge")

                      if op <> "pow" then
                          Expect.stringContains table (string System.Int32.MaxValue) (v.Id + " reaches the upper edge")

          // ---- Phase 584 (D46): an unknown ordering key and an unjoinable union, refused by name ----
          testCase
              "every ordering-key and union vector names the class the reference refuses with, and each refusal has an answered in-schema neighbour"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let named family =
                      vectors |> List.filter (fun v -> v.Id.Split('-')[2] = family)

                  let expect (suffix: string) (verdict: string) (error: string option) =
                      match vectors |> List.tryFind (fun v -> v.Id.EndsWith("-" + suffix)) with
                      | None -> failtestf "no %s vector was rendered" suffix
                      | Some v -> Expect.equal (v.Verdict, v.Error) (verdict, error) v.Id

                  for refused in
                      [ "sort-unknown-key-refused"
                        "pivot-sort-unknown-key-refused"
                        "sort-limit-unknown-key-refused"
                        "window-partition-unknown-key-refused"
                        "window-order-unknown-key-refused" ] do
                      expect ("ordering-" + refused) "error" (Some "UnknownColumn")

                  for answered in
                      [ "sort-known-key"
                        "pivot-sort-known-key"
                        "sort-limit-known-key"
                        "window-known-keys" ] do
                      expect ("ordering-" + answered) "ok" None

                  expect "union-same-types" "ok" None
                  expect "union-int-float-widens" "ok" None
                  expect "union-string-int-refused" "error" (Some "TypeError")
                  expect "union-name-mismatch-refused" "error" (Some "JoinError")

                  Expect.equal (List.length (named "ordering")) 9 "nine ordering vectors"
                  Expect.equal (List.length (named "union")) 4 "four union vectors"

                  // The widening pair answers ONE float column: the join, not the left side's type.
                  let widened =
                      vectors |> List.find (fun v -> v.Id.EndsWith "-union-int-float-widens")

                  match ColumnCodec.decode (Option.get widened.Table) with
                  | Ok(Embedded t) ->
                      Expect.equal
                          (t.Schema |> List.map (fun f -> f.Name, f.Type))
                          [ "g", StringType; "x", FloatType ]
                          "an int beside a float unions as a float"
                  | other -> failtestf "the widened union's table did not decode: %A" other

          testCase "an ordering or union vector whose recorded refusal class is perturbed is red"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  for suffix in
                      [ "-ordering-sort-limit-unknown-key-refused"
                        "-ordering-window-partition-unknown-key-refused"
                        "-union-string-int-refused"
                        "-union-name-mismatch-refused" ] do
                      let v = vectors |> List.find (fun v -> v.Id.EndsWith suffix)
                      Expect.isNone (checkVector v) (v.Id + " agrees with the reference")

                      Expect.isSome
                          (checkVector { v with Error = Some "OverflowError" })
                          (v.Id + " under another class is red")

          testCase "a vector naming a refusal class the reference does not answer is red"
          <| fun _ ->
              // The go-red of the class comparison: the recorded class perturbed, the vector fails.
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let v = vectors |> List.find (fun v -> v.Id.EndsWith "-overflow-mul-above-refused")

                  Expect.isNone (checkVector v) "the recorded vector agrees with the reference"
                  Expect.isSome (checkVector { v with Error = Some "TypeError" }) "another class is red"

                  Expect.isSome
                      (checkVector { v with Verdict = "ok"; Error = None })
                      "an answer where the reference refuses is red"

          // ---- Phase 559 (D44): the tolerance read as a certifying host reads it ----
          testCase
              "a vector's tolerance admits a host-rounded column within its bound and nothing else — a column it does not name, a null, a zero, a sign and a value past the bound are each red"
          <| fun _ ->
              // The go-red of the comparison every certifying leg above now uses. The perturbations
              // are made on a vector's own recorded table, so the case means the same on every host.
              // Since Phase 594 (D54) no vector of the file carries a tolerance — the log columns are
              // pinned — so the bound is declared here over the log vector's two float columns: the
              // comparison is the one a vector whose walk marks a host-rounded column is read by.
              let v =
                  match parseVectors (LawVectorExport.renderTransformVectors ()) with
                  | Ok vectors -> vectors |> List.find (fun v -> v.Id.EndsWith "-power-ln-log10")
                  | Error m -> failtest m

              Expect.isEmpty v.Tolerance "the log vector is byte-exact since Phase 594"

              let tolerance =
                  [ "l", LawVectorExport.hostRoundedUlps; "l10", LawVectorExport.hostRoundedUlps ]

              let recorded = Option.get v.Table
              let mapped = perturbedColumn recorded
              let atRow (row: int) (g: Cell -> Cell) = fun i c -> if i = row then g c else c

              let byUlps k =
                  function
                  | Float x -> Float(nudgeUlps k x)
                  | c -> c

              let agrees = VectorTolerance.tableAgrees tolerance recorded
              Expect.isNone (agrees recorded) "the recorded table agrees with itself"

              for k in [ -2; -1; 1; 2 ] do
                  Expect.isNone (agrees (mapped "l10" (atRow 3 (byUlps k)))) (sprintf "log10 %+d ulps is within" k)
                  Expect.isNone (agrees (mapped "l" (fun _ c -> byUlps k c))) (sprintf "ln %+d ulps, every row" k)

              for k in [ -3; 3; 1000 ] do
                  Expect.isSome (agrees (mapped "l10" (atRow 3 (byUlps k)))) (sprintf "log10 %+d ulps is outside" k)

              Expect.isSome (agrees (mapped "l10" (atRow 0 (fun _ -> Null)))) "a value answered as a null"
              Expect.isSome (agrees (mapped "v" (atRow 0 (fun _ -> Cell.Int 99)))) "a pinned int column moved"
              Expect.isSome (agrees (mapped "g" (atRow 0 (fun _ -> Str "z")))) "a pinned text column moved"

              Expect.isSome
                  (VectorTolerance.tableAgrees [] recorded (mapped "l10" (atRow 3 (byUlps 1))))
                  "with no tolerance a single ulp is a difference"

              Expect.isSome
                  (VectorTolerance.tableAgrees [ "absent", 2 ] recorded (mapped "l10" (atRow 3 (byUlps 1))))
                  "a tolerance naming another column does not cover this one"

              // The measure and its rule, at the edges.
              Expect.equal (VectorTolerance.ulpDistance 1.0 (Math.BitIncrement 1.0)) 1I "adjacent doubles are one apart"

              Expect.equal (VectorTolerance.ulpDistance -1.0 (Math.BitDecrement -1.0)) 1I "below zero as above it"

              Expect.equal
                  (VectorTolerance.ulpDistance Double.Epsilon -Double.Epsilon)
                  2I
                  "the least subnormals are two apart across zero"

              Expect.isTrue (VectorTolerance.floatsAgree 2 0.5 (nudgeUlps 2 0.5)) "two ulps is within two"
              Expect.isFalse (VectorTolerance.floatsAgree 2 0.5 (nudgeUlps 3 0.5)) "three is not"
              Expect.isFalse (VectorTolerance.floatsAgree 2 0.0 Double.Epsilon) "a zero is exact"
              Expect.isFalse (VectorTolerance.floatsAgree 2 0.0 -0.0) "and its sign is pinned"

              Expect.isFalse (VectorTolerance.floatsAgree 2 Double.Epsilon -Double.Epsilon) "opposite signs never agree"

              Expect.isFalse
                  (VectorTolerance.floatsAgree 2 Double.MaxValue Double.PositiveInfinity)
                  "an infinity is exact"

          testCase
              "the committed file's freshness admits a host-rounded answer within its bound and nothing else (Phase 559)"
          <| fun _ ->
              // The freshness question on a host whose function rounds an ulp apart from the emitting
              // host's: the render differs from the file in one host-rounded cell, and that is not
              // staleness — but the same move outside the bound, or anywhere else in the file, is.
              // Since Phase 594 (D54) no vector of the file carries a tolerance, so the render is
              // first given one: the log vector's `l10` declared host-rounded at the recorded bound.
              let plain = LawVectorExport.renderTransformVectors ()

              let v =
                  match parseVectors plain with
                  | Ok vectors -> vectors |> List.find (fun v -> v.Id.EndsWith "-power-ln-log10")
                  | Error m -> failtest m

              let recorded = Option.get v.Table

              let withL10 (k: int) =
                  perturbedColumn recorded "l10" (fun i c ->
                      match c with
                      | Float x when i = 3 -> Float(nudgeUlps k x)
                      | other -> other)

              // The table is a JSON string inside the file: its quotes are escaped there, and the
              // table carries no other character the writer escapes.
              let escaped (wire: string) = wire.Replace("\"", "\\\"")

              let replacedOnce (needle: string) (replacement: string) (text: string) =
                  let i = text.IndexOf(needle, StringComparison.Ordinal)
                  Expect.isGreaterThanOrEqual i 0 "the fixture could not be perturbed: the needle is not in the file"

                  Expect.equal
                      (text.IndexOf(needle, i + 1, StringComparison.Ordinal))
                      -1
                      "the needle occurs once, so the perturbation is the one intended"

                  text.Substring(0, i) + replacement + text.Substring(i + needle.Length)

              Expect.isFalse
                  (agreesWithinTolerance (replacedOnce (escaped recorded) (escaped (withL10 1)) plain) plain)
                  "with no tolerance declared, one ulp is stale"

              let rendered =
                  replacedOnce
                      (escaped recorded + "\"")
                      (escaped recorded
                       + sprintf "\", \"tolerance\": { \"l10\": %d }" LawVectorExport.hostRoundedUlps)
                      plain

              let oneUlp = replacedOnce (escaped recorded) (escaped (withL10 1)) rendered
              let threeUlps = replacedOnce (escaped recorded) (escaped (withL10 3)) rendered
              Expect.notEqual oneUlp rendered "the perturbation moved the file's bytes"
              Expect.isTrue (agreesWithinTolerance oneUlp rendered) "one ulp in a host-rounded column is fresh"
              Expect.isFalse (agreesWithinTolerance threeUlps rendered) "three ulps is not"

              Expect.isFalse
                  (agreesWithinTolerance (replacedOnce "\"seed\": " "\"seed\": 1" rendered) rendered)
                  "a header member that moved is stale"

              Expect.isFalse
                  (agreesWithinTolerance (replacedOnce "\"iterations\": " "\"iterations\": 1" oneUlp) rendered)
                  "and is not hidden behind a within-tolerance vector"

          // ---- Phase 557 (D43), Phase 594 (D54): the tolerance a host-rounded column carries ----
          testCase
              "every vector names exactly the output columns the static walk marks host-rounded, each at the recorded ulp bound, and every power shape is byte-exact"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let mutable withTolerance = 0

                  for v in vectors do
                      match DataFrameCodec.decodePipeline v.Pipeline, ColumnCodec.decode v.Source with
                      | Ok pipeline, Ok(Embedded table) ->
                          let expected =
                              if v.Verdict = "ok" then
                                  LawVectorExport.hostRoundedColumns table pipeline
                                  |> List.map (fun name -> name, LawVectorExport.hostRoundedUlps)
                              else
                                  []

                          Expect.equal
                              v.Tolerance
                              expected
                              (v.Id + ": the tolerance is the walk's mark, column for column")

                          if not (List.isEmpty v.Tolerance) then
                              withTolerance <- withTolerance + 1
                      | _ -> failtestf "%s: the vector did not decode" v.Id

                  // Phase 594 (D54): no scalar function is host-rounded, so no vector carries a bound.
                  Expect.equal withTolerance 0 "no vector of the sample carries a tolerance"

                  // Every power shape is compared byte for byte: the integer routine, the special-value
                  // table, and the pinned `Elementary` routines behind it.
                  for shape in
                      [ "power-int-exponent"
                        "power-int-base"
                        "power-cube-is-repeated-multiply"
                        "power-special-values"
                        "power-float-exponent"
                        "power-exp"
                        "power-ln-log10" ] do
                      let v = vectors |> List.find (fun v -> v.Id.EndsWith shape)
                      Expect.equal v.Verdict "ok" (shape + " is accepted")
                      Expect.isEmpty v.Tolerance (shape + " is byte-exact")

                  let refused = vectors |> List.find (fun v -> v.Id.EndsWith "power-decimal-refused")
                  Expect.equal refused.Verdict "error" "a decimal operand is refused"

                  // The cube vector asserts the routine's bits ARE the spelling's: `same` is true on
                  // every row, and a host whose `pow` is not the routine fails it byte for byte.
                  let cube =
                      vectors |> List.find (fun v -> v.Id.EndsWith "power-cube-is-repeated-multiply")

                  match cube.Table |> Option.map ColumnCodec.decode with
                  | Some(Ok(Embedded t)) ->
                      let same =
                          Table.tryColumn "same" t |> Option.map Column.toCells |> Option.defaultValue []

                      Expect.isNonEmpty same "the cube vector carries the comparison column"
                      Expect.allEqual same (Cell.Bool true) "the routine equals the spelling on every row"
                  | other -> failtestf "the cube vector carries no decodable table (%A)" other

                  Expect.isTrue
                      (vectors |> List.exists (fun v -> v.Verdict = "error"))
                      "a refused pipeline was rendered — the law requires the host to refuse it too"

          testCase
              "the columnar op and delta vectors decode with the public codecs and record what the reference answered"
          <| fun _ ->
              // Phase 321: a decimal through the columnar op wire and the delta wire, beside the
              // evaluator's decimal vectors. Both verdicts on the op wire, every op kind that writes
              // a cell, and a decimal identity on the delta wire must be reached.
              match parseWireVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let failures = vectors |> List.choose checkWireVector
                  Expect.isEmpty failures (sprintf "%A" failures)

                  let ops = vectors |> List.filter (fun v -> v.Case = "columnOp")
                  let deltas = vectors |> List.filter (fun v -> v.Case = "delta")

                  for verdict in [ "ok"; "error" ] do
                      Expect.isTrue
                          (ops |> List.exists (fun v -> str "verdict" v.Expected = Some verdict))
                          (sprintf "a columnOp vector with verdict %s" verdict)

                  for kind in [ "setCell"; "setColumn"; "insertColumn"; "appendRows" ] do
                      Expect.isTrue (ops |> List.exists (fun v -> v.Id.Contains kind)) (sprintf "a %s vector" kind)

                  Expect.isTrue
                      (deltas
                       |> List.exists (fun v ->
                           match str "delta" v.Expected with
                           | Some d -> d.Contains "m:"
                           | None -> false))
                      "a delta vector keys a row by a decimal's canonical token"

          testCase
              "the knot-parameter vectors bind through the public seam and record what the reference answered (Phase 744)"
          <| fun _ ->
              match parseWireVectors (LawVectorExport.renderTransformVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let knots = vectors |> List.filter (fun v -> v.Case = "listParams")
                  Expect.isEmpty (knots |> List.choose checkWireVector) "every listParams vector replays"

                  for kind in [ "linear"; "step"; "monotone-cubic" ] do
                      for outside in [ "clamp"; "null" ] do
                          Expect.isTrue
                              (knots
                               |> List.exists (fun v ->
                                   v.Id.EndsWith(sprintf "curve-%s-%s" kind outside)
                                   && str "verdict" v.Expected = Some "ok"))
                              (sprintf "an answered %s curve under %s" kind outside)

                  for refusal in [ "InvalidKnots"; "UnboundParam" ] do
                      Expect.isTrue
                          (knots |> List.exists (fun v -> str "error" v.Expected = Some refusal))
                          (sprintf "a vector refused %s" refusal)

          testCase "the rendered artefact is LF-only and byte-stable across renders"
          <| fun _ ->
              let once = LawVectorExport.renderTransformVectors ()
              let twice = LawVectorExport.renderTransformVectors ()
              Expect.equal once twice "two renders of the same pin produce the same bytes"

              Expect.isFalse
                  (once.Contains "\r")
                  "the corpus is byte-compared across three operating systems — no CR may reach it"

          testCase
              "the committed conformance/laws vectors are the ones this kit renders, and each is true of this evaluator"
          <| fun _ ->
              // Phase 172: the vectors are AUTHORED here — `conformance/laws/transform-laws.json`
              // at this repository's root — and the shared corpus carries a declared copy. So the
              // oracle question and the freshness question are both asked of the committed file
              // in this checkout, and the suite needs no corpus to certify its own contract.
              let root = OwnedConformance.root ()
              let path = LawVectorExport.transformPath root

              if not (File.Exists path) then
                  failtestf
                      "this repository carries no %s at '%s' — re-run `--emit-laws` (no argument writes into conformance/) and commit the result"
                      LawVectorExport.transformFileName
                      path
              else
                  // Read as bytes-to-text without newline translation: the file is LF and the
                  // comparison is about bytes.
                  let committed = File.ReadAllText path

                  match parseVectors committed with
                  | Error m -> failtest ("the committed vectors did not read: " + m)
                  | Ok vectors ->
                      // First the oracle question — is what the file records still true of
                      // this kit? — because that is the failure a host would suffer.
                      let failures =
                          (vectors |> List.choose checkVector)
                          @ (match parseWireVectors committed with
                             | Ok wire -> wire |> List.choose checkWireVector
                             | Error m -> [ m ])

                      Expect.isEmpty
                          failures
                          (sprintf "the committed vectors disagree with this kit's reference evaluator: %A" failures)

                      // Then the freshness question. Distinct from the above: a rendering
                      // change (a new shape, a reworded description, a `<Version>` move behind
                      // the `kitVersion` stamp) leaves every vector true and the file stale. The
                      // stamp lives in THIS file, so a version cut re-emits it in the same commit
                      // and never reaches across a repository boundary to go red. Asked through the
                      // substrate's one freshness reading, which names the first line that differs.
                      expectFresh
                          committed
                          (LawVectorExport.renderTransformVectors ())
                          "the committed conformance/laws file is not what this kit renders"

          testCase
              "the committed conformance/laws/dataframe-parity.json is the one this kit renders over its authored cases (Phase 1938)"
          <| fun _ ->
              // The answers are computed by the reference at render time, so equality with the
              // render IS the oracle question; the vector read-back below is the host's view of the
              // same file, through the reader the transform family's vectors use.
              let path = LawVectorExport.parityPath (OwnedConformance.root ())

              if not (File.Exists path) then
                  failtestf
                      "this repository carries no %s at '%s' — re-run `--emit-laws` (no argument writes into conformance/) and commit the result"
                      LawVectorExport.parityFileName
                      path
              else
                  let committed = File.ReadAllText path

                  match parseVectors committed with
                  | Error m -> failtest ("the committed parity vectors did not read: " + m)
                  | Ok vectors ->
                      Expect.isNonEmpty vectors "the dataframeParity family carries no vectors"

                      Expect.isEmpty
                          (vectors |> List.choose checkVector)
                          "the committed parity vectors disagree with this kit's reference evaluator"

                      expectFresh
                          committed
                          (LawVectorExport.renderParityVectors ())
                          "the committed conformance/laws/dataframe-parity.json is not what this kit renders"

          testCase
              "the parity vectors pin an aggregate past its range: each refusal is the overflow, and each answer is one the plain formula loses (Phase 25)"
          <| fun _ ->
              // A parity `error` vector names no class, so the file alone cannot say WHY the reference
              // refused. This holds each refusal to the overflow, and each finite answer to a group
              // whose plain total leaves the float range: a host on the plain formula must fail it. An
              // int `sum` is held on its final total: one whose running total alone leaves int32 is answered.
              match parseVectors (LawVectorExport.renderParityVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let vector id =
                      vectors |> List.find (fun v -> v.Id = id)

                  for id in
                      [ "err-groupby-sum-float-past-greatest"
                        "err-groupby-sum-float-past-least"
                        "err-groupby-sum-int-past-greatest"
                        "err-groupby-sum-int-past-least" ] do
                      let v = vector id
                      Expect.equal v.Verdict "error" (id + " is refused")

                      Expect.isNone
                          (checkVector { v with Error = Some "OverflowError" })
                          (id + " is refused as the overflow")

                  let number (cell: Cell) =
                      match cell with
                      | Float x -> x
                      | other -> failtestf "%A is not a float" other

                  let middlePair (xs: float list) =
                      xs |> List.sort |> List.skip (List.length xs / 2 - 1) |> List.take 2

                  // What the plain formula adds before it divides, and the groups whose sum of it leaves
                  // the range; the rest are in-range neighbours.
                  for id, added, overflowing in
                      [ "groupby-mean-past-range", id, [ "a"; "b"; "c" ]
                        "groupby-median-past-range", middlePair, [ "a"; "b" ] ] do
                      let v = vector id
                      Expect.equal v.Verdict "ok" (id + " is answered")

                      let lost =
                          List.zip (cells "k" v.Source) (cells "x" v.Source |> List.map number)
                          |> List.groupBy fst
                          |> List.filter (fun (_, rows) ->
                              rows |> List.map snd |> added |> List.sum |> Double.IsInfinity)
                          |> List.map fst

                      Expect.equal lost (overflowing |> List.map Str) (id + ": the groups the plain formula loses")

                      Expect.all
                          (cells "m" (Option.get v.Table) |> List.map number)
                          Double.IsFinite
                          (id + " answers a finite value for every group")

                  let returning = vector "groupby-sum-int-past-then-back"
                  Expect.equal returning.Verdict "ok" (returning.Id + " is answered")

                  let int64s =
                      cells "x" returning.Source
                      |> List.map (function
                          | Int x -> int64 x
                          | other -> failtestf "%A is not an int" other)

                  for key, rows in List.zip (cells "k" returning.Source) int64s |> List.groupBy fst do
                      let leaves =
                          rows
                          |> List.scan (fun total (_, x) -> total + x) 0L
                          |> List.exists (fun total -> total > int64 Int32.MaxValue || total < int64 Int32.MinValue)

                      Expect.isTrue leaves (sprintf "%s: the running total of %A leaves int32" returning.Id key)

          testCase
              "the parity vectors pin what a cast refuses: each refusal is one row and one cast, and is held to its class (Phase 29)"
          <| fun _ ->
              // The file names no class, so this says WHY the reference refused: a number outside int32
              // is the overflow, and every other refused cast is the type error. One row and one step
              // leave a host nothing else to refuse.
              match parseVectors (LawVectorExport.renderParityVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let overflowing =
                      [ "err-derive-cast-float-int-past-greatest"
                        "err-derive-cast-float-int-past-least"
                        "err-derive-cast-float-int-fraction-past-greatest"
                        "err-derive-cast-float-int-fraction-past-least"
                        "err-derive-cast-decimal-int-past-greatest"
                        "err-derive-cast-decimal-int-past-least" ]

                  let refused =
                      singleRefusals
                          "err-derive-cast-"
                          (function
                          | Cast _ -> Some 1
                          | _ -> None)
                          vectors

                  Expect.equal (idsOfClass "OverflowError" refused) overflowing "the casts refused as the overflow"

                  Expect.equal
                      (idsOfClass "TypeError" refused)
                      (refused |> List.map _.Id |> List.except overflowing)
                      "every other refused cast is the type error"

          testCase
              "the parity vectors pin what dateDiffDays, datePart and substr refuse in a text: each refusal is one row and one call, and is a type error (Phases 31 and 32)"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderParityVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  for prefix, count, columnsRead in
                      [ "err-derive-date-diff-days-",
                        44,
                        (function
                        | ApplyFn(DateDiffDays, [ Col _; Col _ ]) -> Some 2
                        | _ -> None)
                        "err-derive-date-part-",
                        47,
                        (function
                        | ApplyFn(DatePart, [ Lit(Str("year" | "month" | "day")); Col _ ]) -> Some 1
                        | _ -> None)
                        "err-derive-substr-",
                        7,
                        (function
                        | ApplyFn(Substr, [ Col _; Lit(Int _); Lit(Int _) ]) -> Some 1
                        | _ -> None) ] do
                      let refused = singleRefusals prefix columnsRead vectors
                      Expect.equal (List.length refused) count (prefix + ": every refusal is here")

                      Expect.equal
                          (idsOfClass "TypeError" refused)
                          (refused |> List.map _.Id)
                          (prefix + ": every refusal is the type error")

          testCase
              "the parity vectors pin the order of text by UTF-16 unit: each answer that reads the order is lost by a host that orders by code point (Phase 33)"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderParityVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let vector id =
                      vectors |> List.find (fun v -> v.Id = id)

                  let texts name id =
                      cells name (vector id).Source
                      |> List.map (function
                          | Str s -> s
                          | other -> failtestf "%A is not text" other)

                  let leastAndGreatest order xs =
                      let sorted = List.sortWith order xs
                      List.head sorted, List.last sorted

                  let bounds order groups =
                      let pairs = groups |> List.map (leastAndGreatest order)
                      [ "lo", pairs |> List.map (fst >> Str); "hi", pairs |> List.map (snd >> Str) ]

                  // Each vector's id, whether its answer reads the order, and the columns that hold the
                  // answer, worked out from its source under a given order.
                  let expected: (string * bool * ((string -> string -> int) -> (string * Cell list) list)) list =
                      [ "sort-text-asc",
                        true,
                        fun order -> [ "x", texts "x" "sort-text-asc" |> List.sortWith order |> List.map Str ]
                        "sort-text-desc",
                        true,
                        fun order ->
                            [ "x",
                              texts "x" "sort-text-desc"
                              |> List.sortWith (fun a b -> order b a)
                              |> List.map Str ]
                        "sort-text-second-key",
                        true,
                        fun order ->
                            let id = "sort-text-second-key"

                            let rows =
                                List.zip (texts "k" id) (texts "x" id)
                                |> List.sortWith (fun (k1, x1) (k2, x2) ->
                                    match String.CompareOrdinal(k1, k2) with
                                    | 0 -> order x1 x2
                                    | c -> c)

                            [ "k", rows |> List.map (fst >> Str); "x", rows |> List.map (snd >> Str) ]

                        for op, readsOrder, holds in
                            [ "eq", false, (fun c -> c = 0)
                              "ne", false, (fun c -> c <> 0)
                              "lt", true, (fun c -> c < 0)
                              "le", true, (fun c -> c <= 0)
                              "gt", true, (fun c -> c > 0)
                              "ge", true, (fun c -> c >= 0) ] do
                            let id = "derive-text-" + op

                            id,
                            readsOrder,
                            fun order ->
                                [ "o", List.map2 (fun l r -> Bool(holds (order l r))) (texts "l" id) (texts "r" id) ]

                        "filter-text-lt-literal",
                        true,
                        fun order ->
                            [ "x",
                              texts "x" "filter-text-lt-literal"
                              |> List.filter (fun x -> order x "\uff21" < 0)
                              |> List.map Str ]
                        "groupby-text-min-max", true, (fun order -> bounds order [ texts "x" "groupby-text-min-max" ])
                        "groupby-text-min-max-by-key",
                        true,
                        fun order ->
                            let id = "groupby-text-min-max-by-key"

                            List.zip (texts "k" id) (texts "x" id)
                            |> List.groupBy fst
                            |> List.map (snd >> List.map snd)
                            |> bounds order
                        "groupby-text-key-then-sort",
                        true,
                        fun order ->
                            let groups =
                                texts "x" "groupby-text-key-then-sort"
                                |> List.countBy id
                                |> List.sortWith (fun (a, _) (b, _) -> order a b)

                            [ "x", groups |> List.map (fst >> Str); "n", groups |> List.map (snd >> Int) ]
                        "window-text-rank",
                        true,
                        fun order ->
                            let xs = texts "x" "window-text-rank"

                            [ "rk",
                              xs
                              |> List.map (fun x ->
                                  Int(1 + (xs |> List.filter (fun y -> order y x < 0) |> List.length))) ] ]

                  Expect.equal
                      (expected |> List.map (fun (id, _, _) -> id))
                      (vectors |> List.map _.Id |> List.filter _.Contains("-text-"))
                      "every vector over the order of text is held here"

                  for id, readsOrder, answer in expected do
                      let recorded = Option.get (vector id).Table
                      let byUnit = answer (fun a b -> String.CompareOrdinal(a, b))

                      Expect.equal
                          (byUnit |> List.map (fun (name, _) -> name, cells name recorded))
                          byUnit
                          (id + " answers in the order of UTF-16 units")

                      Expect.equal
                          (answer byCodePoint <> byUnit)
                          readsOrder
                          (id + ": whether an order by code point loses the answer")

          testCase
              "the parity vectors pin a cast of an instant to a coarser unit: each pair of units refuses a value the target cannot hold and answers one it can (Phase 34)"
          <| fun _ ->
              match parseVectors (LawVectorExport.renderParityVectors ()) with
              | Error m -> failtest m
              | Ok vectors ->
                  let units =
                      [ TimeUnit.Seconds
                        TimeUnit.Milliseconds
                        TimeUnit.Microseconds
                        TimeUnit.Nanoseconds ]

                  let pairs =
                      [ for source in units do
                            for target in units do
                                if not (TimeUnit.widens source target) then
                                    let name unit =
                                        (ColumnType.tag (TimestampType unit)).Replace('_', '-')

                                    source, target, sprintf "derive-cast-%s-%s" (name source) (name target) ]

                  Expect.equal pairs.Length 6 "every pair of a unit and a coarser one"

                  let castOf target =
                      function
                      | Cast(TimestampType unit, Col "x") when unit = target -> Some 1
                      | _ -> None

                  for source, target, id in pairs do
                      let refused = singleRefusals ("err-" + id + "-finer") (castOf target) vectors
                      Expect.equal (idsOfClass "TypeError" refused) [ "err-" + id + "-finer" ] (id + " refuses")

                      let fits = vectors |> List.find (fun v -> v.Id = id)

                      Expect.equal
                          (DataFrameCodec.decodePipeline fits.Pipeline)
                          (Ok [ Derive("y", Cast(TimestampType target, Col "x")) ])
                          (id + " is the same cast")

                      let sourceCells = cells "x" fits.Source
                      Expect.equal (cells "y" (Option.get fits.Table)) sourceCells (id + " answers the value as it is")

                      // A host that reads the column's type, and not the value, loses one or the other.
                      for v in fits :: refused do
                          match ColumnCodec.decode v.Source with
                          | Ok(Embedded t) ->
                              Expect.equal
                                  (t.Schema |> List.map _.Type)
                                  [ TimestampType source ]
                                  (v.Id + " casts a column of the source unit")
                          | other -> failtestf "not an embedded table: %A" other

          testCase
              "the corpus copy of laws/transform-laws.json is fresh — always checked; FUARAN_CORE_CORPUS_FRESHNESS decides only whether a finding is fatal"
          <| fun _ ->
              // Phase 130 decided that an absent corpus FAILS where the leg was asked for; Phase
              // 172 kept that on the leg it was written for. Phase 216 moves the DISCOVERY: this
              // leg is decided by the corpus's PRESENCE, so a version move that restales the copy
              // is heard here, on the run that caused it, rather than in CI minutes later. The
              // comparison is still the workspace copy registry's `fingerprint` equality
              // (the copy registry's check), refined into the two readings above.
              match SiblingCorpus.freshness LawVectorExport.familyDirName with
              | SiblingCorpus.NotChecked(why, true) -> failtest why
              | SiblingCorpus.NotChecked(why, false) ->
                  // Never a quiet pass: a single-repository checkout has no corpus at all, and
                  // "nothing to check" must not read as "everything checked".
                  printfn "%s" (banner "CORPUS COPY NOT CHECKED" [ why ])
                  Console.Out.Flush()
                  skiptest why
              | SiblingCorpus.Compare(root, fatal) ->
                  let copy = LawVectorExport.transformPath root
                  let owned = LawVectorExport.transformPath (OwnedConformance.root ())

                  if not (File.Exists owned) then
                      // A defect in THIS repository, and nothing to do with the corpus — so it is
                      // fatal whatever the ask says.
                      failtestf
                          "this repository carries no %s at '%s' — nothing to compare the copy against; re-run `%s` and commit conformance/"
                          LawVectorExport.transformFileName
                          owned
                          emitHere

                  let reading =
                      if File.Exists copy then
                          classify (File.ReadAllText copy) (File.ReadAllText owned)
                      else
                          CopyMissing

                  match describe copy fatal reading with
                  | None -> ()
                  | Some text -> announce text fatal

          testCase "a fingerprint drops a BOM and NOTHING else - the equality has no hole in its first character"
          <| fun _ ->
              // Found by taking the reading from the registry's own normalisation rather than from
              // a copy of it: `StartsWith(string)` compares by the current culture, under which
              // U+FEFF is IGNORABLE, so the obvious spelling answered true for every text and
              // quietly removed the first character of any document that had no BOM. Both sides of
              // a comparison lost the same character, so nothing was ever reported wrongly - but
              // the one equality this repository's published copies are held to was blind to their
              // first byte, and could not tell an empty document from a crash.
              Expect.equal (OwnedConformance.fingerprint "{ \"a\": 1 }") "{ \"a\": 1 }" "no BOM, nothing dropped"

              Expect.equal
                  (OwnedConformance.fingerprint "\uFEFF{ \"a\": 1 }")
                  "{ \"a\": 1 }"
                  "a leading BOM is dropped, and only it"

              Expect.equal (OwnedConformance.fingerprint "") "" "an empty document fingerprints rather than throwing"
              Expect.equal (OwnedConformance.fingerprint "\n\n  \n") "" "a document of blank lines fingerprints empty"

              Expect.notEqual
                  (OwnedConformance.fingerprint "{ \"a\": 1 }")
                  (OwnedConformance.fingerprint "[ \"a\", 1 ]")
                  "two documents differing only in their first character are not the same copy"

              Expect.equal
                  (String.concat "\n" (fingerprintLines (LawVectorExport.renderTransformVectors ())))
                  (OwnedConformance.fingerprint (LawVectorExport.renderTransformVectors ()))
                  "the reading's lines ARE the fingerprint's, by construction"

          testCase "the two readings are told apart, and a stamp move never masks a content divergence"
          <| fun _ ->
              // The go-red both ways. A perturbed VECTOR and a perturbed STAMP must not produce the
              // same report, and the pair of them must read as the divergence — otherwise the
              // separation would be a way of hiding one behind the other, which is worse than not
              // separating them at all.
              let kit = LawVectorExport.renderTransformVectors ()

              let replaceFirst (needle: string) (replacement: string) (text: string) =
                  match text.IndexOf(needle, StringComparison.Ordinal) with
                  | -1 -> failtestf "the fixture could not be perturbed: '%s' is not in the rendered file" needle
                  | i -> text.Substring(0, i) + replacement + text.Substring(i + needle.Length)

              let kitStamp =
                  match stampOf kit with
                  | Some s -> s
                  | None -> failtest "the rendered file carries no readable stamp"

              let stampPerturbed =
                  replaceFirst
                      (sprintf "\"%s\": \"%s\"" stampMember kitStamp)
                      (sprintf "\"%s\": \"%s-perturbed\"" stampMember kitStamp)
                      kit

              // Inside a vector, and valid JSON: the copy claims the reference refused a pipeline
              // it in fact evaluated.
              let vectorPerturbed =
                  replaceFirst "\"verdict\": \"ok\"" "\"verdict\": \"error\"" kit

              let bothPerturbed =
                  replaceFirst
                      (sprintf "\"%s\": \"%s\"" stampMember kitStamp)
                      (sprintf "\"%s\": \"%s-perturbed\"" stampMember kitStamp)
                      vectorPerturbed

              Expect.equal (classify kit kit) Fresh "an unperturbed copy is fresh"

              match classify stampPerturbed kit with
              | StampOnly(copyStamp, k) ->
                  Expect.equal copyStamp (kitStamp + "-perturbed") "the copy's own stamp is quoted"
                  Expect.equal k kitStamp "this kit's stamp is quoted beside it"
              | other -> failtestf "a stamp-only perturbation read as %A" other

              match classify vectorPerturbed kit with
              | VectorsDiffer _ -> ()
              | other -> failtestf "a perturbed VECTOR read as %A — the content divergence was not seen" other

              match classify bothPerturbed kit with
              | VectorsDiffer _ -> ()
              | other ->
                  failtestf
                      "a copy whose stamp AND vectors both moved read as %A — a version move would mask a real divergence"
                      other

              // And the reports themselves are different text, each naming its own reading and both
              // naming both commands. A separation only the type sees is not one a reader gets.
              let reportOf reading =
                  match describe "C:\\corpus\\laws\\transform-laws.json" false reading with
                  | Some t -> t
                  | None -> failtestf "%A produced no report" reading

              let stampReport = reportOf (classify stampPerturbed kit)
              let vectorReport = reportOf (classify vectorPerturbed kit)

              Expect.notEqual stampReport vectorReport "the two readings are reported differently"
              Expect.stringContains stampReport "STAMP ONLY" "the stamp reading says which reading it is"
              Expect.stringContains stampReport kitStamp "the stamp reading names both stamps"
              Expect.stringContains vectorReport "VECTORS DIFFER" "the divergence says which reading it is"

              Expect.isFalse
                  (vectorReport.Contains "STAMP ONLY")
                  "a content divergence is never reported as the derived-lockstep case"

              for report in [ stampReport; vectorReport ] do
                  Expect.stringContains report emitHere "the report names the in-repository re-emit"
                  Expect.stringContains report emitCopy "the report names the corpus re-emit"

          testCase "presence decides whether the copy is compared; the ask decides only what a finding costs"
          <| fun _ ->
              // The four quadrants, hermetically: a synthesised corpus root and a directory that is
              // not one, so nothing here depends on whether this machine happens to hold the corpus.
              let scratch =
                  Path.Combine(Path.GetTempPath(), "fuaran-core-216-" + Guid.NewGuid().ToString("N"))

              let corpus = Path.Combine(scratch, "corpus")
              let notCorpus = Path.Combine(scratch, "not-a-corpus")

              try
                  Directory.CreateDirectory(Path.Combine(corpus, LawVectorExport.familyDirName))
                  |> ignore

                  Directory.CreateDirectory notCorpus |> ignore

                  File.WriteAllText(Path.Combine(corpus, "manifest.json"), "{ \"schema\": \"s\", \"idl\": \"i\" }")

                  let ask = Some "1"
                  let dont = None

                  let at (askValue: string option) (dir: string) =
                      SiblingCorpus.freshnessWith askValue (Some dir) LawVectorExport.familyDirName scratch

                  match at dont corpus with
                  | SiblingCorpus.Compare(root, fatal) ->
                      Expect.equal root corpus "a present corpus is compared even when the leg was not asked for"
                      Expect.isFalse fatal "and a finding against it is not fatal there"
                  | other -> failtestf "an unasked-for run with a corpus present read as %A" other

                  match at ask corpus with
                  | SiblingCorpus.Compare(_, fatal) -> Expect.isTrue fatal "the ask is what makes a finding fatal"
                  | other -> failtestf "an asked-for run with a corpus present read as %A" other

                  match at dont notCorpus with
                  | SiblingCorpus.NotChecked(why, fatal) ->
                      Expect.isFalse fatal "no corpus and no ask is reported, not failed"
                      Expect.stringContains why "NOT CHECKED" "and it says so in those words"
                  | other -> failtestf "an unasked-for run with no corpus read as %A" other

                  match at ask notCorpus with
                  | SiblingCorpus.NotChecked(_, fatal) ->
                      Expect.isTrue fatal "asked for and absent still FAILS — D31 is unchanged"
                  | other -> failtestf "an asked-for run with no corpus read as %A" other
              finally
                  try
                      Directory.Delete(scratch, true)
                  with _ ->
                      () ]
