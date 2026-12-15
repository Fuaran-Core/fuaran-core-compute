module Fuaran.Compute.Tests.PipelineSpecCorpus

// ---------------------------------------------------------------------------
// Phase 604 (`DECISIONS.md` D83) — the pipeline wire specification's corpus, generated here and
// certified here.
//
// The specification is a separate repository (`fuaran-pipeline-specification`); its `wire-fixtures/`
// corpus is a BUILD INPUT of this repository's gate. This module does three things with it:
//
//   * EMITS it. The round-trip and hash vectors are the wire-surface harness's own documents
//     (`WireSurfaceTests.documentsOf`, one per case of every union the pipeline reaches), each realised
//     into a document the reader accepts, plus the declared pipelines of `PipelineHashSample`; the
//     reject and accept vectors are written below by hand, each with the refusal (or the reading) this
//     repository's reader gives it. A case added to `Transform` or `ColExpr` therefore lands in the
//     emission without anyone listing it, and the freshness test then reds until the specification's
//     corpus is regenerated in the same change-set (the forward-coupling rule, D83). The `tree`
//     family (Phase 668, D668.1) is the same for the pipeline tree: the harness's tree specimens and
//     every tree, op and script the pipeline-tree law cases (PipelineTreeVectors) take or answer.
//   * RESOLVES it. `FUARAN_PIPELINE_SPEC` names a checkout explicitly; otherwise the checkout beside
//     this repository's MAIN working tree, under the directory name `Fuaran-Pipeline-Specification`
//     (the name is the interface, the specification's DECISIONS.md settles it). An absent corpus
//     FAILS, naming every path tried and the remedy. There is no skip: the gate certifies against it.
//   * CERTIFIES against it (PipelineSpecTests): every vector the manifest enumerates runs, the count
//     run equals the count enumerated, and a mutated document goes red.
//
//   dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-pipeline-corpus <specification root>
// ---------------------------------------------------------------------------

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Fuaran.Core
open Fuaran.Compute

/// The variable naming a checkout of the specification explicitly — the form CI uses.
[<Literal>]
let variable = "FUARAN_PIPELINE_SPEC"

/// The directory the specification is cloned under, beside this repository's main working tree.
[<Literal>]
let directoryName = "Fuaran-Pipeline-Specification"

[<Literal>]
let cloneUrl = "https://github.com/Fuaran-Core/fuaran-pipeline-specification.git"

/// The `specification` member the corpus's manifest declares.
[<Literal>]
let specificationId = "compute-pipeline-wire"

let remedy =
    String.concat
        "\n"
        [ sprintf
              "  Clone the specification beside this repository's main working tree:  git clone %s %s"
              cloneUrl
              directoryName
          sprintf "  or point %s at an existing checkout (the repository root, which holds wire-fixtures/)." variable
          "  The gate certifies against this corpus; it is a build input, and there is no skip." ]

/// Why `root` is not a checkout of the specification, or `None` when it is.
let fault (root: string) : string option =
    let manifest = Path.Combine(root, "wire-fixtures", "manifest.json")

    if not (File.Exists manifest) then
        Some(sprintf "no wire-fixtures/manifest.json under '%s'" root)
    else
        match Json.parse (File.ReadAllText manifest) with
        | Ok(JObj fields) when
            fields
            |> List.exists (fun (k, v) -> k = "specification" && v = JStr specificationId)
            ->
            None
        | _ -> Some(sprintf "'%s' does not declare \"specification\": \"%s\"" manifest specificationId)

/// The specification checkout: `FUARAN_PIPELINE_SPEC` when set, else the directory beside this
/// repository's main working tree. `Error` names every path tried and the remedy.
let resolveWith (variableValue: string option) (from: string) : Result<string, string> =
    match variableValue |> Option.filter (String.IsNullOrWhiteSpace >> not) with
    | Some root ->
        match fault root with
        | None -> Ok(Path.GetFullPath root)
        | Some why -> Error(sprintf "%s names '%s', which is not the specification: %s\n%s" variable root why remedy)
    | None ->
        match SiblingCorpus.mainWorkingTreeFrom from with
        | Error why ->
            Error(sprintf "the main working tree could not be read (%s), and %s is unset\n%s" why variable remedy)
        | Ok main ->
            let candidate =
                Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator main), directoryName)

            match fault candidate with
            | None -> Ok candidate
            | Some why ->
                Error(
                    sprintf
                        "the pipeline wire specification's corpus is ABSENT: %s unset, and beside the main working tree '%s': %s\n%s"
                        variable
                        main
                        why
                        remedy
                )

let resolve () : Result<string, string> =
    resolveWith (Option.ofObj (Environment.GetEnvironmentVariable variable)) (Snapshots.repoFile "")

// ---- the vectors ------------------------------------------------------------

/// A refusal by this repository's reader of a corpus document: the dataframe codec's, for a pipeline;
/// the pipeline-tree codec's, for a tree, an op or a script (Phase 668).
type ReaderRefusal =
    | PipelineRefusal of ColumnError
    | TreeRefusal of string

/// One vector of the corpus. `Text` is the document's exact bytes (UTF-8, no trailing newline).
type Vector =
    {
        Family: string
        Name: string
        Kind: string
        Text: string
        /// The union case a harness document reaches (`Transform.Filter`), for a round-trip or hash vector.
        Case: string option
        /// The refusal class a reject vector names, and how the corpus's own tooling detects it.
        Reject: (string * string) option
        /// Does this repository's reader give a reject vector the refusal its class names?
        Refused: (ReaderRefusal -> bool) option
        /// The document the vector's file is: `pipeline`, or, in the `tree` family, `tree`, `op` or
        /// `script` (Phase 668). The manifest names it for the `tree` family only.
        Document: string
        Description: string
    }

    member v.Id = v.Family + "/" + v.Name
    member v.File = v.Family + "/" + v.Name + ".json"

let private byPipelineReader (refused: ColumnError -> bool) (r: ReaderRefusal) =
    match r with
    | PipelineRefusal e -> refused e
    | TreeRefusal _ -> false

let private sha256Hex (text: string) =
    SHA256.HashData(Encoding.UTF8.GetBytes text)
    |> Array.map (fun b -> b.ToString "x2")
    |> String.concat ""

/// What this repository's reader makes of one corpus document: its canonical re-encoding, and each
/// digest the manifest records for it by member name — a pipeline's `digest` (its pipeline hash); a
/// tree's `digest` (its content address, `sha256:` and the digits) and `pipelineHash` (the hash of
/// the pipeline it lowers to); nothing for an op or a script (Phase 668).
type Reading =
    { Canonical: string
      Digests: (string * Result<string, string>) list }

/// Read one corpus document as the document it is.
let read (document: string) (text: string) : Result<Reading, ReaderRefusal> =
    match document with
    | "tree" ->
        PipelineTreeWire.decode text
        |> Result.mapError TreeRefusal
        |> Result.map (fun t ->
            { Canonical = PipelineTreeWire.encode t
              Digests =
                [ "digest", Ok("sha256:" + PipelineTree.contentAddress t)
                  "pipelineHash", Pipeline.hash (PipelineTree.lower t) ] })
    | "op" ->
        PipelineTreeCodec.decodeOp text
        |> Result.mapError TreeRefusal
        |> Result.map (fun op ->
            { Canonical = PipelineTreeCodec.encodeOp op
              Digests = [] })
    | "script" ->
        PipelineTreeCodec.decodeScript text
        |> Result.mapError TreeRefusal
        |> Result.map (fun ops ->
            { Canonical = PipelineTreeCodec.encodeScript ops
              Digests = [] })
    | _ ->
        DataFrameCodec.decodePipeline text
        |> Result.mapError PipelineRefusal
        |> Result.map (fun p ->
            { Canonical = DataFrameCodec.encodePipeline p
              Digests = [ "digest", Pipeline.hash p ] })

let private decodeOrFail (what: string) (text: string) : Transform list =
    match DataFrameCodec.decodePipeline text with
    | Ok p -> p
    | Error e -> failwithf "%s does not decode: %A\n%s" what e text

// A union case's corpus name, kebab-cased: `GroupBy` -> `group-by`, `KMeans` -> `kmeans`, `HC0` -> `hc0`.
let private kebab (s: string) =
    let sb = StringBuilder()

    s
    |> Seq.iteri (fun i ch ->
        if i > 0 && Char.IsUpper ch && (Char.IsLower s[i - 1] || Char.IsDigit s[i - 1]) then
            sb.Append '-' |> ignore

        sb.Append(Char.ToLowerInvariant ch) |> ignore)

    sb.ToString()

/// The unions whose cases are Fuaran.Core's column wire (an embedded source's schema and columns):
/// that wire is Core's, specified and certified by Core, and cited rather than restated here.
let private coreOwned = set [ "ColumnData"; "ColumnType"; "Validity"; "TimeUnit" ]

/// Which family a harness document's union belongs to.
let private familyOf (union: string) : string =
    match union with
    | "Transform" -> "step"
    | "ColExpr" -> "expr"
    | "Cell" -> "cell"
    | "DataSource" -> "source"
    | u when u.StartsWith "Slot<" -> "slot"
    | _ -> "token"

/// The vector's name within its family.
let private nameOf (union: string) (case: string) : string =
    match familyOf union with
    | "token" -> union.ToLowerInvariant() + "-" + kebab case
    | "slot" -> union.Substring(5, union.Length - 6).ToLowerInvariant() + "-" + kebab case
    | _ -> kebab case

/// The four aggregate functions that read a weight column (Phase 617, D617.1).
let private weightedAggregates =
    set [ "weightedSum"; "weightedMean"; "weightedVariance"; "effectiveN" ]

/// The reflective builder writes the shortest value of each type — `"s"` for every string — which is
/// the right exemplar for a byte baseline and not always a value a reader accepts. Realising swaps in
/// the smallest value that IS one, where the member's meaning needs it: a unit text, a date, an
/// instant, a decimal. An aggregate keeps its `weight` only where its function reads one (Phase 617):
/// the builder fills every option, and a weight beside `sum` is a document the step refuses, which
/// would also move every unweighted aggregate's vector for a member it does not carry.
let rec private realise (v: JVal) : JVal =
    match v with
    | JObj fields ->
        let tag =
            fields |> List.tryPick (fun (k, x) -> if k = "$type" then Some x else None)

        let unweighted =
            match fields |> List.tryPick (fun (k, x) -> if k = "fn" then Some x else None) with
            | Some(JStr fn) -> not (weightedAggregates.Contains fn)
            | _ -> false

        JObj(
            fields
            |> List.filter (fun (k, _) -> not (unweighted && k = "weight"))
            |> List.map (fun (k, x) ->
                match k, x, tag with
                | "unit", JStr "ss", _ -> k, JStr "m"
                | "value", JStr "s", Some(JStr "Date") -> k, JStr "2026-01-15"
                | "value", JStr "s", Some(JStr "Timestamp") -> k, JStr "2026-01-15T09:30:00Z"
                | "value", JStr "s", Some(JStr "Decimal") -> k, JStr "12.5"
                | _ -> k, realise x)
        )
    | JArr xs -> JArr(xs |> List.map realise)
    | x -> x

/// A family and a link the estimator fits are a PAIR: a document reaching one family (or one link)
/// with the builder's first link (or family) beside it may name a pair the reader refuses. The first
/// admitted partner, in declaration order, is taken instead.
let private families =
    [ "gaussian"
      "poisson"
      "gamma"
      "tweedie"
      "quasiPoisson"
      "binomial"
      "quasiBinomial"
      "inverseGaussian"
      "negativeBinomial" ]

let private links =
    [ "identity"
      "log"
      "logit"
      "probit"
      "cloglog"
      "inverse"
      "inverseSquare"
      "sqrt" ]

let rec private setFitMember (memberName: string) (value: string) (v: JVal) : JVal =
    match v with
    | JObj fields when
        fields |> List.exists (fun (k, _) -> k = "family")
        && fields |> List.exists (fun (k, _) -> k = "link")
        ->
        JObj(
            fields
            |> List.map (fun (k, x) ->
                if k = memberName then
                    k, JStr value
                else
                    k, setFitMember memberName value x)
        )
    | JObj fields -> JObj(fields |> List.map (fun (k, x) -> k, setFitMember memberName value x))
    | JArr xs -> JArr(xs |> List.map (setFitMember memberName value))
    | x -> x

let private admittedPartner (union: string) (doc: JVal) : JVal =
    let decodes (d: JVal) =
        DataFrameCodec.decodePipeline (Canonical.write Rendering.CrossHost d)
        |> Result.isOk

    if decodes doc then
        doc
    else
        let candidates =
            match union with
            | "FitFamily" -> links |> List.map (fun l -> setFitMember "link" l doc)
            | "FitLink" -> families |> List.map (fun f -> setFitMember "family" f doc)
            | _ -> []

        candidates |> List.tryFind decodes |> Option.defaultValue doc

/// The harness's per-case documents, realised: one hash vector per case of every union the pipeline
/// root reaches, outside the unions Core owns.
let harnessVectors () : Vector list =
    let root =
        WireSurfaceTests.roots
        |> List.find (fun r ->
            match r with
            | WireSurfaceTests.Derived(_, "pipeline", _, _, _) -> true
            | _ -> false)

    let _, cases = WireSurfaceTests.documentsOf root

    let docs = WireSurfaceTests.documentsOf root |> fst |> Map.ofList

    [ for name, _, case, _ in cases do
          // `pipeline / Slot<Cell>.Lit`: the union's readable name is the text between the label and the case.
          let reached = name.Substring(name.IndexOf " / " + 3)
          let union = reached.Substring(0, reached.Length - case.Length - 1)

          if not (coreOwned.Contains union) then
              let emitted = docs[name]

              let realised =
                  match Json.parse emitted with
                  | Ok v -> realise v |> admittedPartner union
                  | Error e -> failwithf "harness document %s is not JSON: %A" name e

              let text =
                  decodeOrFail name (Canonical.write Rendering.CrossHost realised)
                  |> DataFrameCodec.encodePipeline

              yield
                  { Family = familyOf union
                    Name = nameOf union case
                    Kind = "hash"
                    Text = text
                    Case = Some(union + "." + case)
                    Reject = None
                    Refused = None
                    Document = "pipeline"
                    Description =
                      sprintf
                          "The wire-surface harness's document for %s.%s: the shortest pipeline reaching that case, every optional member present."
                          union
                          case } ]

/// The `cast` target types (Fuaran.Core's column type tags), one vector each: the harness reaches
/// those tags through an embedded source's schema, which is Core's wire, so the pipeline's own use of
/// them is pinned here.
let castVectors () : Vector list =
    [ for ty in ColumnType.all do
          let text = DataFrameCodec.encodePipeline [ Derive("y", Cast(ty, Col "x")) ]

          yield
              { Family = "token"
                Name = "cast-type-" + (ColumnType.tag ty).Replace('_', '-')
                Kind = "hash"
                Text = text
                Case = Some("ColExpr.Cast")
                Reject = None
                Refused = None
                Document = "pipeline"
                Description = sprintf "A `cast` to the column type `%s`, by its tag." (ColumnType.tag ty) } ]

/// Phase 895: the specification's `Int64` cell at the edges a string carries and a double does not
/// (its D12), and a comparison with one past 2^53 — hash vectors with no case, as the reject vectors are
/// written by hand.
let int64Vectors () : Vector list =
    let lit (v: int64) = [ Filter(Lit(Int64 v)) ]

    let vector family name pipeline description =
        { Family = family
          Name = name
          Kind = "hash"
          Text = DataFrameCodec.encodePipeline pipeline
          Case = None
          Reject = None
          Refused = None
          Document = "pipeline"
          Description = description }

    [ vector
          "pipeline"
          "int64-key-compare"
          [ Filter(Binary(Ge, Cast(Int64Type, Col "key"), Lit(Int64 9007199254740993L))) ]
          "A 64-bit integer column compared with a 64-bit literal past 2^53: the column `key` cast to `int64`, kept where it is at least `9007199254740993`, a value no double holds."
      vector
          "cell"
          "int64-max"
          (lit System.Int64.MaxValue)
          "The largest 64-bit integer cell, `9223372036854775807`, as its decimal digits in a string."
      vector
          "cell"
          "int64-min"
          (lit System.Int64.MinValue)
          "The smallest 64-bit integer cell, `-9223372036854775808`, as its decimal digits in a string."
      vector
          "cell"
          "int64-past-double"
          (lit 9007199254740993L)
          "A 64-bit integer cell one past 2^53, `9007199254740993`: the first integer a double cannot hold, which a string carries exactly." ]

/// The declared pipelines (PipelineHashSample) that have canonical bytes: the worked examples the
/// text cites, and the ones the node leg reproduces.
let sampleVectors () : Vector list =
    [ for id, p in PipelineHashSample.pipelines do
          match Pipeline.canonicalText p with
          | Ok text ->
              yield
                  { Family = "pipeline"
                    Name = id
                    Kind = "hash"
                    Text = text
                    Case = None
                    Reject = None
                    Refused = None
                    Document = "pipeline"
                    Description = sprintf "A declared pipeline (`%s`): see the specification's worked examples." id }
          | Error _ -> () ]

let private notJson (kind: JsonErrorKind option) (e: ColumnError) =
    match e, kind with
    | NotJson j, Some k -> j.Kind = k
    | NotJson j, None -> j.Kind <> DuplicateMember && j.Kind <> NullNotRepresentable
    | _ -> false

let private shapeSays (needle: string) (e: ColumnError) =
    match e with
    | MalformedShape m -> m.Contains(needle: string)
    | _ -> false

let private litRefused (e: ColumnError) =
    match e with
    | TypeMismatch("lit", _, "value") -> true
    | _ -> false

let private reject family name cls detect (refused: ColumnError -> bool) text description =
    { Family = family
      Name = name
      Kind = "reject"
      Text = text
      Case = None
      Reject = Some(cls, detect)
      Refused = Some(byPipelineReader refused)
      Document = "pipeline"
      Description = description }

/// The reject vectors, each with the refusal this repository's reader gives it.
let rejectVectors () : Vector list =
    [ reject
          "pipeline"
          "reject-not-json"
          "not-json"
          "rule"
          (notJson None)
          """[{"$type":"distinct"}"""
          "A document that is not JSON: the closing bracket is missing."
      reject
          "pipeline"
          "reject-not-a-list"
          "not-a-pipeline"
          "schema"
          (shapeSays "expected a JSON array of transform steps")
          """{"$type":"distinct"}"""
          "A single step where a pipeline (a list of steps) is expected."
      reject
          "pipeline"
          "reject-null-member"
          "null-member"
          "schema"
          (notJson (Some NullNotRepresentable))
          """[{"$type":"limit","n":null,"offset":0}]"""
          "A member whose value is null. Absence is structural: a member is omitted, never null."
      reject
          "pipeline"
          "reject-repeated-member"
          "repeated-member"
          "rule"
          (notJson (Some DuplicateMember))
          """[{"$type":"limit","n":1,"n":2,"offset":0}]"""
          "One member named twice in one object: no ordering makes it deterministic."
      reject
          "step"
          "reject-unknown-step"
          "unknown-tag"
          "schema"
          (shapeSays "unknown tag 'explode'")
          """[{"$type":"explode","column":"items"}]"""
          "A step whose `$type` is not a registered step kind."
      reject
          "step"
          "reject-missing-type"
          "missing-member"
          "schema"
          (shapeSays "has no \"$type\"")
          """[{"pred":{"$type":"col","name":"active"}}]"""
          "A step with no `$type` discriminator."
      reject
          "step"
          "reject-missing-member"
          "missing-member"
          "schema"
          (fun e ->
              match e with
              | MissingField "expr" -> true
              | _ -> shapeSays "\"expr\"" e)
          """[{"$type":"derive","name":"total"}]"""
          "A `derive` step without its required `expr` member."
      reject
          "step"
          "reject-wrong-type"
          "wrong-type"
          "schema"
          (shapeSays "expected string")
          """[{"$type":"derive","expr":{"$type":"col","name":"a"},"name":7}]"""
          "A `derive` step whose `name` is a number where a string is required."
      reject
          "step"
          "reject-int-out-of-range"
          "wrong-type"
          "schema"
          (shapeSays "expected int")
          """[{"$type":"limit","n":3000000000,"offset":0}]"""
          "A 32-bit integer member holding a token outside the signed 32-bit range."
      reject
          "step"
          "reject-int-fraction"
          "wrong-type"
          "schema"
          (shapeSays "expected int")
          """[{"$type":"limit","n":1.5,"offset":0}]"""
          "A 32-bit integer member holding a token with a fraction."
      reject
          "step"
          "reject-fit-pair"
          "invalid-value"
          "rule"
          (shapeSays "the binomial family is not fitted under the identity link")
          """[{"$type":"fit","control":{"maxIter":25,"tol":1E-08},"family":"binomial","groupBy":[],"intercept":true,"link":"identity","output":"coefficients","predictors":[{"expr":{"$type":"col","name":"dose"},"name":"dose"}],"response":"survived"}]"""
          "A `fit` step naming a family and a link that are not an admitted pair."
      reject
          "expr"
          "reject-unknown-expr"
          "unknown-tag"
          "schema"
          (shapeSays "unknown tag 'magic'")
          """[{"$type":"filter","pred":{"$type":"magic"}}]"""
          "An expression whose `$type` is not a registered expression kind."
      reject
          "expr"
          "reject-unit-text"
          "invalid-value"
          "rule"
          (shapeSays "is not a unit")
          """[{"$type":"derive","expr":{"$type":"convert","expr":{"$type":"col","name":"d"},"unit":"furlongs"},"name":"e"}]"""
          "A `convert` expression whose `unit` is not unit text."
      reject
          "cell"
          "reject-date-text"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Date","value":"15/01/2026"}}}]"""
          "A `Date` cell whose value is not the date's canonical text."
      reject
          "cell"
          "reject-date-calendar"
          "invalid-value"
          "rule"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Date","value":"2026-02-30"}}}]"""
          "A `Date` cell of the right shape naming a day the calendar does not have."
      reject
          "cell"
          "reject-timestamp-text"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Timestamp","value":"2026-01-15 09:30:00"}}}]"""
          "A `Timestamp` cell whose value is not the instant's canonical text."
      reject
          "cell"
          "reject-timestamp-trailing-zero"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Timestamp","value":"2026-01-15T09:30:00.250Z"}}}]"""
          "A `Timestamp` cell whose fraction ends in a zero: one instant has one text."
      // Phase 895: the specification's `Int64` cell (its D12). Every spelling but the canonical digits
      // in a string is refused; no spelling of one is read leniently, so there is no accept vector.
      reject
          "cell"
          "reject-int64-fraction"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":"1.5"}}}]"""
          "A 64-bit integer cell whose text carries a fraction. Its text is digits with an optional `-`, and nothing else."
      reject
          "cell"
          "reject-int64-leading-zero"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":"007"}}}]"""
          "A 64-bit integer cell whose digits carry a leading zero: one integer has one text."
      reject
          "cell"
          "reject-int64-negative-zero"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":"-0"}}}]"""
          "A 64-bit integer cell written `-0`. Zero is written `0`."
      // This reader's JSON layer refuses an integer token it cannot hold exactly, so the document is
      // refused before its cell is read (`MalformedNumber`); the class is the specification's.
      reject
          "cell"
          "reject-int64-number"
          "wrong-type"
          "schema"
          (notJson (Some MalformedNumber))
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":9007199254740993}}}]"""
          "A 64-bit integer cell whose value is a JSON number. It travels as its decimal digits in a string: a reader whose numbers are doubles would read this one as 9007199254740992."
      reject
          "cell"
          "reject-int64-out-of-range"
          "invalid-value"
          "rule"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":"9223372036854775808"}}}]"""
          "A 64-bit integer cell one past the signed 64-bit range."
      reject
          "cell"
          "reject-int64-plus-sign"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Int64","value":"+7"}}}]"""
          "A 64-bit integer cell whose text carries a `+`. A non-negative value is written unsigned."
      reject
          "cell"
          "reject-decimal-text"
          "invalid-value"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Decimal","value":"1.5e3"}}}]"""
          "A `Decimal` cell whose value carries an exponent."
      reject
          "cell"
          "reject-non-finite"
          "wrong-type"
          "schema"
          litRefused
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Float","value":"NaN"}}}]"""
          "A `Float` cell carrying a quoted non-finite token. No pipeline document carries a non-finite float."
      reject
          "cell"
          "reject-unknown-cell"
          "unknown-tag"
          "schema"
          (shapeSays "unknown tag 'Money'")
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Money","value":"1"}}}]"""
          "A cell whose `$type` is not a registered cell kind."
      reject
          "slot"
          "reject-seed-number"
          "wrong-type"
          "schema"
          (shapeSays "a seed is a signed 64-bit integer")
          """[{"$type":"kmeans","features":[{"expr":{"$type":"col","name":"x"},"name":"x"}],"groupBy":[],"k":2,"maxIterations":10,"output":"assignments","restarts":1,"seed":7,"silhouette":false,"standardise":true}]"""
          "A seed written as a JSON number. A seed is a 64-bit integer and travels as its decimal digits in a string."
      reject
          "slot"
          "reject-seed-leading-zero"
          "invalid-value"
          "schema"
          (shapeSays "a seed is a signed 64-bit integer")
          """[{"$type":"kmeans","features":[{"expr":{"$type":"col","name":"x"},"name":"x"}],"groupBy":[],"k":2,"maxIterations":10,"output":"assignments","restarts":1,"seed":"007","silhouette":false,"standardise":true}]"""
          "A seed whose digits carry a leading zero: one integer has one text."
      reject
          "slot"
          "reject-seed-out-of-range"
          "invalid-value"
          "rule"
          (shapeSays "a seed is a signed 64-bit integer")
          """[{"$type":"kmeans","features":[{"expr":{"$type":"col","name":"x"},"name":"x"}],"groupBy":[],"k":2,"maxIterations":10,"output":"assignments","restarts":1,"seed":"9223372036854775808","silhouette":false,"standardise":true}]"""
          "A seed one past the signed 64-bit range."
      reject
          "slot"
          "reject-param-name"
          "wrong-type"
          "schema"
          (shapeSays "\"$param\" must be a JSON string")
          """[{"$type":"limit","n":{"$param":7},"offset":0}]"""
          "A parameter slot whose `$param` is not a string."
      reject
          "token"
          "reject-join-kind"
          "unknown-tag"
          "schema"
          (shapeSays "unknown tag 'sideways'")
          """[{"$type":"join","how":"sideways","on":[{"a":"k","b":"k"}],"source":{"ref":"lookup","schema":[]}}]"""
          "A join whose `how` is not a registered join kind."
      reject
          "token"
          "reject-aggregate"
          "unknown-tag"
          "schema"
          (shapeSays "unknown tag 'mode'")
          """[{"$type":"groupBy","aggs":[{"fn":"mode","name":"m","of":"x"}],"keys":["k"]}]"""
          "An aggregate whose `fn` is not a registered aggregate function." ]

let private accept family name text description =
    { Family = family
      Name = name
      Kind = "accept"
      Text = text
      Case = None
      Reject = None
      Refused = None
      Document = "pipeline"
      Description = description }

/// The accept vectors: non-canonical spellings every reader must read, and read as the canonical
/// document the manifest records.
let acceptVectors () : Vector list =
    [ accept
          "pipeline"
          "accept-member-order"
          """[{"name":"net","expr":{"right":{"name":"discount","$type":"col"},"op":"sub","left":{"name":"amount","$type":"col"},"$type":"binary"},"$type":"derive"}]"""
          "Members in an order other than the canonical one. A reader matches members by name; the canonical document, and so the hash, are the sorted one's."
      accept
          "pipeline"
          "accept-whitespace"
          "[\n  { \"$type\": \"filter\",\n    \"pred\": { \"$type\": \"col\", \"name\": \"active\" } },\n  { \"$type\": \"distinct\" }\n]"
          "Insignificant whitespace between tokens. A reader ignores it; the canonical document carries none."
      accept
          "pipeline"
          "accept-unknown-member"
          """[{"$type":"distinct","note":"added by a later version"}]"""
          "A member this version does not define. A reader ignores it, which is what makes adding a member additive."
      accept
          "step"
          "accept-string-escapes"
          """[{"$type":"derive","expr":{"$type":"lit","cell":{"$type":"Str","value":"a\/b\ncé"}},"name":"t"}]"""
          "A string spelled with escapes the canonical form does not use (`\\/`, `\\n`, `\\u00e9`). The value is the same; the canonical text writes `/` and `é` literally and the line feed as `\\u000a`."
      accept
          "cell"
          "accept-decimal-text"
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Decimal","value":"012.50"}}}]"""
          "Decimal text with a leading and a trailing zero. A reader reads the number it names; the canonical text is `12.5`."
      accept
          "cell"
          "accept-decimal-integer-token"
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Decimal","value":7}}}]"""
          "A decimal written as an integer token, which is exact. The canonical text is the string `\"7\"`."
      accept
          "expr"
          "accept-unit-spelling"
          """[{"$type":"derive","expr":{"$type":"convert","expr":{"$type":"col","name":"force"},"unit":"m.kg/(s.s)"},"name":"newtons"}]"""
          "A unit text the grammar parses that is not the unit's canonical text. A reader reads the unit; the canonical text is `kg.m/s2`."
      accept
          "step"
          "accept-std-errors-classical"
          """[{"$type":"fit","control":{"maxIter":25,"tol":1E-08},"family":"gaussian","groupBy":[],"intercept":true,"link":"identity","output":"coefficients","predictors":[{"expr":{"$type":"col","name":"price"},"name":"price"}],"response":"sales","stdErrors":"classical"}]"""
          "A fit naming classical standard errors, which the canonical form says by omitting `stdErrors`."
      accept
          "source"
          "accept-ref-without-schema"
          """[{"$type":"union","source":{"ref":"archive"}}]"""
          "A source by reference without the empty `schema` member the canonical form writes."
      accept
          "cell"
          "accept-float-layout"
          """[{"$type":"filter","pred":{"$type":"lit","cell":{"$type":"Float","value":1.0e-5}}}]"""
          "A float token in a layout other than the canonical one. The canonical layout of the same double is `1E-05`." ]

// ---- the tree family (Phase 668) ----------------------------------------------

let private treeVector name document kind text description =
    { Family = "tree"
      Name = name
      Kind = kind
      Text = text
      Case = None
      Reject = None
      Refused = None
      Document = document
      Description = description }

let private kindOf (document: string) =
    if document = "tree" then "hash" else "round-trip"

let private describe (document: string) (reached: string) =
    match document with
    | "tree" ->
        sprintf
            "A pipeline tree (%s). Decode and re-encode it byte for byte; `digest` is its content address, node ids included, and `pipelineHash` the pipeline hash of the steps it lowers to, ids excluded."
            reached
    | "op" -> sprintf "An op (%s). Decode and re-encode it byte for byte." reached
    | _ -> sprintf "An op script (%s). Decode and re-encode it byte for byte." reached

/// The documents of the pipeline-tree law cases (PipelineTreeVectors): every tree, op and script a
/// case takes or answers, each once, named for the first case and member that carries it. A case
/// added there lands here without anyone listing it.
let private lawCaseVectors () : Vector list =
    let documentOf (memberName: string) =
        match memberName with
        | "tree"
        | "before"
        | "after" -> Some "tree"
        | "op" -> Some "op"
        | "script"
        | "left"
        | "right" -> Some "script"
        | _ -> None

    let found =
        [ for c in PipelineTreeVectors.cases do
              let answered =
                  match c.Run() with
                  | CorpusCell.Row fields -> fields
                  | _ -> []

              for role, fields in [ "", c.Input; "result-", answered ] do
                  for memberName, cell in fields do
                      match documentOf memberName, cell with
                      | Some document, CorpusCell.Value(JStr text) ->
                          let reached =
                              if role = "" then
                                  sprintf "the `%s` the edit case `%s` takes" memberName c.Id
                              else
                                  sprintf "the `%s` the edit case `%s` answers" memberName c.Id

                          yield c.Id + "-" + role + memberName, document, text, reached
                      | _ -> () ]

    found
    |> List.distinctBy (fun (_, _, text, _) -> text)
    |> List.map (fun (name, document, text, reached) ->
        treeVector name document (kindOf document) text (describe document reached))

/// The wire-surface harness's tree documents: a tree of one step, every op kind and a script of them.
let private specimenVectors () : Vector list =
    let docs =
        WireSurfaceTests.roots
        |> List.pick (fun r ->
            match r with
            | WireSurfaceTests.Specimens(_, "pipelineTree", docs) -> Some(docs ())
            | _ -> None)

    [ for name, text in docs do
          let document, vectorName =
              if name.EndsWith " / tree" then
                  "tree", "specimen-tree"
              elif name.EndsWith " / script" then
                  "script", "specimen-script"
              else
                  match Json.parse text with
                  | Ok(JObj fields) ->
                      match fields |> List.tryPick (fun (k, v) -> if k = "$type" then Some v else None) with
                      | Some(JStr tag) -> "op", "specimen-op-" + kebab tag
                      | _ -> failwithf "harness op %s has no $type" name
                  | _ -> failwithf "harness op %s is not an object" name

          yield
              treeVector
                  vectorName
                  document
                  (kindOf document)
                  text
                  (describe document "the wire-surface harness's, reaching every member its kind names") ]

let private treeReject name document cls detect (needle: string) text description =
    { Family = "tree"
      Name = name
      Kind = "reject"
      Text = text
      Case = None
      Reject = Some(cls, detect)
      Refused =
        Some(fun r ->
            match r with
            | TreeRefusal e -> e.Contains needle
            | PipelineRefusal _ -> false)
      Document = document
      Description = description }

let private treeAccept name document text description =
    { treeVector name document "accept" text description with
        Kind = "accept" }

/// The tree family's authored vectors: malformed nodes and ill-typed edits, each with the refusal
/// this repository's reader gives it, and the spellings a reader must read.
let treeAuthoredVectors () : Vector list =
    [ treeReject
          "reject-not-a-node"
          "tree"
          "not-a-pipeline"
          "schema"
          "expected object, got array"
          "[]"
          "An array where a tree (a node) is expected."
      treeReject
          "reject-unknown-node"
          "tree"
          "unknown-tag"
          "schema"
          "got folder"
          """{"$type":"folder","children":[],"id":"pipeline"}"""
          "A node whose `$type` is neither `pipeline` nor `step`."
      treeReject
          "reject-missing-children"
          "tree"
          "missing-member"
          "schema"
          "missing property: children"
          """{"$type":"pipeline","children":[{"$type":"step","id":"s0","step":{"$type":"distinct"}}],"id":"pipeline"}"""
          "A step without its `children` member. A step's children are always written, empty."
      treeReject
          "reject-null-id"
          "tree"
          "null-member"
          "schema"
          "null is not representable"
          """{"$type":"pipeline","children":[],"id":null}"""
          "A node whose id is null."
      treeReject
          "reject-root-not-the-pipeline"
          "tree"
          "ill-shaped"
          "schema"
          "the root is not the pipeline"
          """{"$type":"step","children":[],"id":"s0","step":{"$type":"distinct"}}"""
          "A tree whose root is a step: the root of a tree is the pipeline."
      treeReject
          "reject-pipeline-under-the-pipeline"
          "tree"
          "ill-shaped"
          "schema"
          "a pipeline is a child of the pipeline"
          """{"$type":"pipeline","children":[{"$type":"pipeline","children":[],"id":"inner"}],"id":"pipeline"}"""
          "A pipeline node as a child of the pipeline: every child of the root is a step."
      treeReject
          "reject-step-holds-children"
          "tree"
          "ill-shaped"
          "schema"
          "a step holds children"
          """{"$type":"pipeline","children":[{"$type":"step","children":[{"$type":"step","children":[],"id":"s1","step":{"$type":"distinct"}}],"id":"s0","step":{"$type":"distinct"}}],"id":"pipeline"}"""
          "A step holding a child: a step holds none."
      treeReject
          "reject-repeated-id"
          "tree"
          "ill-shaped"
          "rule"
          "two nodes carry this id"
          """{"$type":"pipeline","children":[{"$type":"step","children":[],"id":"s0","step":{"$type":"distinct"}},{"$type":"step","children":[],"id":"s0","step":{"$type":"limit","n":10,"offset":0}}],"id":"pipeline"}"""
          "Two steps carrying one id. An op addresses a node by its id, so a tree with a repeated id has no single reading."
      treeReject
          "reject-unknown-step"
          "tree"
          "unknown-tag"
          "schema"
          "unknown tag 'explode'"
          """{"$type":"pipeline","children":[{"$type":"step","children":[],"id":"s0","step":{"$type":"explode"}}],"id":"pipeline"}"""
          "A step node whose payload is not a step of this version: the payload is read as a pipeline's step is."
      treeReject
          "reject-unknown-op"
          "op"
          "unknown-tag"
          "schema"
          "got explode"
          """{"$type":"explode","target":"s0"}"""
          "An op whose `$type` is not one of the six ops."
      treeReject
          "reject-op-missing-member"
          "op"
          "missing-member"
          "schema"
          "missing property: newParent"
          """{"$type":"moveNode","target":"s0"}"""
          "A `moveNode` without its `newParent`."
      treeReject
          "reject-op-target-not-a-string"
          "op"
          "wrong-type"
          "schema"
          "expected string, got int"
          """{"$type":"removeNode","target":0}"""
          "An ill-typed edit: a `removeNode` whose `target` is a number. A node is addressed by its id, a string, never by a position."
      treeReject
          "reject-op-order-not-a-list"
          "op"
          "wrong-type"
          "schema"
          "expected array, got string"
          """{"$type":"reorderChildren","order":"s0","parent":"pipeline"}"""
          "An ill-typed edit: a `reorderChildren` whose `order` is a string where an array of ids is required."
      treeReject
          "reject-script-not-a-list"
          "script"
          "not-a-pipeline"
          "schema"
          "expected array, got object"
          """{"$type":"removeNode","target":"s0"}"""
          "A single op where a script (an array of ops) is expected."
      treeAccept
          "accept-tree-member-order"
          "tree"
          "{ \"id\": \"pipeline\", \"note\": \"added by a later version\",\n  \"children\": [ { \"step\": { \"$type\": \"distinct\" }, \"id\": \"s0\", \"children\": [], \"$type\": \"step\" } ],\n  \"$type\": \"pipeline\" }"
          "A tree with its members out of order, insignificant whitespace and a member this version does not define. A reader reads it as the canonical tree the manifest records, whose content address and pipeline hash are those it records."
      treeAccept
          "accept-op-member-order"
          "op"
          """{"newParent":"pipeline","target":"s0","$type":"moveNode"}"""
          "An op with its members out of order. A reader matches members by name; `canonical` is the op it reads." ]

/// Every vector of the `tree` family.
let treeVectors () : Vector list =
    specimenVectors () @ lawCaseVectors () @ treeAuthoredVectors ()

/// Every vector, in the manifest's order: family by family, and by name within a family.
let familyOrder =
    [ "pipeline"; "step"; "expr"; "cell"; "slot"; "token"; "source"; "tree" ]

let vectors () : Vector list =
    let all =
        sampleVectors ()
        @ harnessVectors ()
        @ castVectors ()
        @ int64Vectors ()
        @ rejectVectors ()
        @ acceptVectors ()
        @ treeVectors ()

    let dup = all |> List.countBy _.Id |> List.filter (fun (_, n) -> n > 1)

    if not dup.IsEmpty then
        failwithf "two vectors share an id: %A" dup

    all |> List.sortBy (fun v -> List.findIndex ((=) v.Family) familyOrder, v.Name)

// ---- the manifest ------------------------------------------------------------

/// A JSON value written for a reader: two-space indent, members in the order given, an array of
/// scalars on one line. Deterministic, so the emission is a fixed point.
let rec private pretty (indent: string) (v: JVal) : string =
    let inner = indent + "  "

    let scalar (x: JVal) =
        match x with
        | JObj _
        | JArr _ -> false
        | _ -> true

    match v with
    | JObj [] -> "{}"
    | JObj fields ->
        let members =
            fields
            |> List.map (fun (k, x) -> inner + Canonical.write Rendering.CrossHost (JStr k) + ": " + pretty inner x)

        "{\n" + String.concat ",\n" members + "\n" + indent + "}"
    | JArr [] -> "[]"
    | JArr xs when xs |> List.forall scalar -> "[ " + (xs |> List.map (pretty inner) |> String.concat ", ") + " ]"
    | JArr xs ->
        "[\n"
        + (xs |> List.map (fun x -> inner + pretty inner x) |> String.concat ",\n")
        + "\n"
        + indent
        + "]"
    | x -> Canonical.write Rendering.CrossHost x

/// The manifest entry of one vector. A hash vector records its digests; an accept vector the canonical
/// document it is read as and that document's digests; a reject vector its class and detection. A
/// `tree`-family entry also names the document its file is (Phase 668).
let private entry (v: Vector) : JVal =
    let reading (text: string) =
        match read v.Document text with
        | Ok r -> r
        | Error e -> failwithf "%s does not read: %A\n%s" v.Id e text

    let digests (r: Reading) =
        r.Digests
        |> List.map (fun (name, h) ->
            match h with
            | Ok h -> name, JStr h
            | Error e -> failwithf "%s has no %s: %s" v.Id name e)

    let common =
        [ yield "id", JStr v.Id
          yield "family", JStr v.Family
          yield "kind", JStr v.Kind
          if v.Family = "tree" then
              yield "document", JStr v.Document
          yield "file", JStr v.File
          yield "sha256", JStr(sha256Hex v.Text) ]

    let specific =
        match v.Kind with
        | "hash" ->
            [ yield! digests (reading v.Text)
              match v.Case with
              | Some c -> yield "case", JStr c
              | None -> () ]
        | "accept" ->
            let r = reading v.Text
            ("canonical", JStr r.Canonical) :: digests r
        | "round-trip" -> []
        | _ ->
            match v.Reject with
            | Some(cls, detect) -> [ "reject", JStr cls; "detect", JStr detect ]
            | None -> []

    JObj(common @ specific @ [ "description", JStr v.Description ])

/// The manifest's text.
let manifestText (vs: Vector list) : string =
    let present =
        familyOrder |> List.filter (fun f -> vs |> List.exists (fun v -> v.Family = f))

    pretty
        ""
        (JObj
            [ "specification", JStr specificationId
              "formatVersion", JInt 1
              "hashAlgorithm", JStr Pipeline.hashAlgorithm
              "families", JArr(present |> List.map JStr)
              // Nothing reserved: Phase 668 added the `tree` family the specification reserved for 603's
              // tree form. The member stays, empty (convention 12).
              "reservedFamilies", JArr []
              "schemas",
              JObj
                  [ "pipeline", JStr "../schemas/v1/pipeline.schema.json"
                    "tree", JStr "../schemas/v1/tree.schema.json"
                    "op", JStr "../schemas/v1/op-script.schema.json#/$defs/op"
                    "script", JStr "../schemas/v1/op-script.schema.json" ]
              "generator",
              JStr "dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-pipeline-corpus <specification root>"
              "vectors", JArr(vs |> List.map entry) ])
    + "\n"

/// Every file the emission writes under `wire-fixtures/`, by its path relative to that directory.
let emission () : (string * string) list =
    let vs = vectors ()
    ("manifest.json", manifestText vs) :: (vs |> List.map (fun v -> v.File, v.Text))

/// Write the emission into `<root>/wire-fixtures/`, removing any vector file it no longer emits.
let write (root: string) : string list =
    let fixtures = Path.Combine(root, "wire-fixtures")
    let files = emission ()

    for family in familyOrder do
        let dir = Path.Combine(fixtures, family)

        if Directory.Exists dir then
            for f in Directory.GetFiles(dir, "*.json") do
                File.Delete f

    for rel, text in files do
        let path = Path.Combine(fixtures, rel)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllBytes(path, UTF8Encoding(false).GetBytes text)

    files |> List.map fst
