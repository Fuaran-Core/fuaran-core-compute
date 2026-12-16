namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec

/// Phase 355 — the canonical wire codec for an incremental state, so the state outlives the
/// process that built it: encode it after a run, store it, and decode it at the start of the next
/// run in any process, on any host.
///
/// **What the encoding carries** is everything a refresh reads: the pipeline and its planned form
/// (the classification is a pure function of the planned form and is recomputed, so no encoding
/// can carry a plan that disagrees with its pipeline), the env, the identity scheme, the source,
/// the result, the row, group, order, relation and window caches, and the footprint. Cells are written EXACTLY (their own
/// case, their own text, the sign of a zero), because a cached cell stands in for an evaluation.
/// The prepared and chunked working forms are not carried: their sharing is by object identity,
/// which no wire holds, so a decoded state answers `refreshPrepared` over a pipeline of derives as
/// any state another path built does — every chunk once, then by identity again.
///
/// **The key** (`IncrementalStateKey`) is the pipeline's canonical hash and the source's
/// fingerprint. A refresh over a decoded state compares the pipeline by that hash, and
/// `decodeOver` compares the source a consumer supplies by that fingerprint; a mismatch on either
/// is a full evaluation with the reason in the footprint (`PipelineChanged` for the pipeline;
/// `DeltaIsFullRefresh` for the source, because a state built over another table can vouch for no
/// row of this one, which is what the top delta says). A stale or foreign state can make a run
/// slower and cannot make it wrong.
///
/// **A damaged encoding is refused.** The document carries a SHA-256 digest of its canonical body
/// and decode recomputes it, so a truncated or altered encoding is a `ColumnError`, never a state.
/// The digest detects damage, not forgery: the caches are the encoder's word about its own
/// evaluation, exactly as a state held in memory is, so an encoding is stored state and not an
/// untrusted input.
///
/// Rendered through `Canon`, so the bytes are identical on every host. Fable-clean.
module IncrementalCodec =

    /// The canonical hash of a pipeline: SHA-256 (lowercase hex) of its canonical wire string
    /// (`DataFrameCodec.encodePipeline`). Two pipelines with one wire string have one hash, and
    /// are one pipeline to a decoded state.
    let pipelineHash (pipeline: Transform list) : string = StateWire.pipelineHash pipeline

    /// The fingerprint of a source: SHA-256 (lowercase hex) of its exact canonical encoding — the
    /// schema, the columns in the table's own order, and every cell under its own case. It reads
    /// the whole table; a host with a cheaper change signal uses that to decide WHETHER to load
    /// a state, and this to decide whether the state may answer.
    let sourceFingerprint (source: Table) : string = StateWire.sourceFingerprint source

    /// The key a state is stored under: the hash of its pipeline and the fingerprint of the source
    /// it was last evaluated against.
    let keyOf (state: IncrementalEval) : IncrementalStateKey =
        { Pipeline =
            if state.PipelineKey <> "" then
                state.PipelineKey
            else
                StateWire.pipelineHash state.Pipeline
          Source = StateWire.sourceFingerprint state.Source.Value }

    // ---- encode ----

    /// The slot of a reference the state holds no value in.
    let private absent: JVal = JObj []

    let private ints (xs: int[]) : JVal = JStr(StateWire.intsText xs)

    /// A run of cells, or the absent slot for an array the state does not hold.
    let private cells (xs: Cell[]) : JVal =
        if isNull (box xs) then absent else StateWire.runJson xs

    let private cellList (xs: Cell list) : JVal =
        if isNull (box xs) then
            absent
        else
            StateWire.runJson (Array.ofList xs)

    /// Rows held as lists (a group's aggregate cells, a relation's key cells) as a matrix.
    let private listRows (rows: Cell list[]) : JVal =
        StateWire.matrixJson (
            rows
            |> Array.map (fun r ->
                if isNull (box r) then
                    Unchecked.defaultof<Cell[]>
                else
                    Array.ofList r)
        )

    let private defectJson (d: DeltaDefect) : JVal =
        match d with
        | EmptyScheme -> Canonical.typed "emptyScheme" []
        | EmptyRowKey -> Canonical.typed "emptyRowKey" []
        | NegativeOrdinal i -> Canonical.typed "negativeOrdinal" [ "index", JInt i ]
        | DuplicateRow r -> Canonical.typed "duplicateRow" [ "row", JStr r ]
        | MixedAddressing(s, r) -> Canonical.typed "mixedAddressing" [ "scheme", JStr s; "row", JStr r ]
        | EmptyColumnName -> Canonical.typed "emptyColumnName" []
        | DuplicateInvalidatedColumn n -> Canonical.typed "duplicateInvalidatedColumn" [ "name", JStr n ]
        | SchemeMismatch(l, r) -> Canonical.typed "schemeMismatch" [ "left", JStr l; "right", JStr r ]
        | MissingIdentity(s, i) -> Canonical.typed "missingIdentity" [ "scheme", JStr s; "index", JInt i ]
        | DuplicateIdentity(s, k) -> Canonical.typed "duplicateIdentity" [ "scheme", JStr s; "key", JStr k ]

    let private reasonJson (r: FallBackReason) : JVal =
        match r with
        | StepNotRowLocal v -> Canonical.typed "stepNotRowLocal" [ "verb", JStr v ]
        | AggregateStepNotLast v -> Canonical.typed "aggregateStepNotLast" [ "verb", JStr v ]
        | DeltaIsFullRefresh -> Canonical.typed "deltaIsFullRefresh" []
        | OrdinalAddressing -> Canonical.typed "ordinalAddressing" []
        | SourceSchemaMoved -> Canonical.typed "sourceSchemaMoved" []
        | EnvChanged -> Canonical.typed "envChanged" []
        | PipelineChanged -> Canonical.typed "pipelineChanged" []
        | RowIdentityUnusable d -> Canonical.typed "rowIdentityUnusable" [ "defect", defectJson d ]
        | UnresolvedSlotParam(v, p) -> Canonical.typed "unresolvedSlotParam" [ "verb", JStr v; "param", JStr p ]
        | WindowFrameUnbounded fn -> Canonical.typed "windowFrameUnbounded" [ "fn", JStr fn ]
        | JoinNotRowPreserving kind -> Canonical.typed "joinNotRowPreserving" [ "kind", JStr kind ]
        | AggregateStepRepeated v -> Canonical.typed "aggregateStepRepeated" [ "verb", JStr v ]
        | FitInputNotMaintained v -> Canonical.typed "fitInputNotMaintained" [ "verb", JStr v ]

    let private recomputeJson (r: Recompute) : JVal =
        match r with
        | Primed n -> Canonical.typed "primed" [ "rowsEvaluated", JInt n ]
        | ReusedPrior -> Canonical.typed "reusedPrior" []
        | RowsRecomputed n -> Canonical.typed "rowsRecomputed" [ "rowsEvaluated", JInt n ]
        | GroupsRecomputed(n, g) ->
            Canonical.typed "groupsRecomputed" [ "rowsEvaluated", JInt n; "groupsRecomputed", JInt g ]
        | FullRecompute(n, reason) ->
            Canonical.typed "fullRecompute" [ "rowsEvaluated", JInt n; "reason", reasonJson reason ]

    /// A prefix-fold window's run: its frame's schema, its orderings, each partition's key cells
    /// and the cells it wrote, in the carrier it wrote them in (a float run keeps its floats exact,
    /// as a cell does).
    let private windowRunMembers (run: WindowRun) : (string * JVal) list =
        let out =
            match run.Out with
            | RunFloats(values, present) ->
                Canonical.typed
                    "floats"
                    [ "values", JStr(StateWire.floatsText values)
                      "present", JStr(StateWire.boolsText present) ]
            | RunInts values -> Canonical.typed "ints" [ "values", ints values ]
            | RunCells values -> Canonical.typed "cells" [ "values", cells values ]

        [ "cols", StateWire.schemaJson run.Cols
          "arrival", ints run.Arrival
          "perm", ints run.Perm
          "bounds", ints run.Bounds
          "keys", StateWire.matrixJson run.Keys
          "out", out
          "column", cellList run.Column.Value ]

    /// The groups' member lists: each group's member count (`-1` for a group the state holds no
    /// list for), then every member in order as its index in `tokens`, where it is one of the
    /// source's rows, or `-1` for one that is not, which is then the next of `literals`.
    let private groupMembersJson (tokens: string[]) (groups: string list[]) : JVal =
        let slotOf = System.Collections.Generic.Dictionary<string, int>()

        if groups.Length > 0 then
            for i in 0 .. tokens.Length - 1 do
                slotOf[tokens[i]] <- i

        let counts = Array.zeroCreate<int> groups.Length
        let members = ResizeArray<int>()
        let literals = ResizeArray<string>()

        for g in 0 .. groups.Length - 1 do
            let m = groups[g]

            if isNull (box m) then
                counts[g] <- -1
            else
                let mutable count = 0

                for token in m do
                    match slotOf.TryGetValue token with
                    | true, i -> members.Add i
                    | _ ->
                        members.Add -1
                        literals.Add token

                    count <- count + 1

                counts[g] <- count

        JObj
            [ "counts", ints counts
              "members", ints (members.ToArray())
              "literals", StateWire.stringsJson (literals.ToArray()) ]

    /// The state's members but its source, which `encodeWith` renders on its own (its text is
    /// also what the key's fingerprint is taken over).
    ///
    /// Every large member is a run (Phase 357): the row tokens and the group tokens as packed
    /// strings, each step's cached cells as a run aligned with them, the indexes as packed ints,
    /// and the row-shaped caches as matrices.
    /// Phase 592 — a maintained fit's state (`DECISIONS.md` D53): the design's layout and, per group (in
    /// token order), its token, its members as indices into the state's row tokens, and its data
    /// accumulator in `RegressionWire`'s form — IEEE-754 bit patterns, so a decoded fit continues to the
    /// same bits.
    let private fitJson (tokens: string[]) (m: DataFrame.FitMemo) : JVal =
        let index = System.Collections.Generic.Dictionary<string, int>(tokens.Length)

        for j in 0 .. tokens.Length - 1 do
            index[tokens[j]] <- j

        JObj
            [ "layout", JStr m.Layout
              "groups",
              JArr(
                  m.Groups
                  |> Map.toList
                  |> List.map (fun (token, (members, acc)) ->
                      JObj
                          [ "token", JStr token
                            "members", ints (members |> Array.map (fun t -> index[t]))
                            "acc", RegressionWire.accumulatorToJson acc ])
              ) ]

    let private stateMembers (s: IncrementalEval) : (string * JVal) list =
        let chunks =
            match s.ChunksTouched with
            | Some n -> [ "chunksTouched", JInt n ]
            | None -> []

        // Phase 592 — emitted only where a maintained fit left state, so every other state's bytes are
        // the bytes they were.
        let fit =
            if Map.isEmpty s.FitState.Groups && s.FitState.Layout = "" then
                []
            else
                [ "fit", fitJson (RowChunks.toArray s.Tokens) s.FitState ]

        ([ "scheme", JStr s.Scheme
           "pipeline", JArr(s.Pipeline |> List.map DataFrameCodec.encodeTransform)
           "planned", JArr(s.Planned |> List.map DataFrameCodec.encodeTransform)
           "env",
           JArr(
               s.Env
               |> Map.toList
               |> List.map (fun (name, c) -> JArr [ JStr name; StateWire.cellJson c ])
           )
           "output", StateWire.tableJson s.Output.Value
           // Phase 451 — the chunked caches are flattened: the wire form is the flat arrays'.
           "tokens", StateWire.stringsJson (RowChunks.toArray s.Tokens)
           "stepCells", JArr(s.StepCells |> Array.map (RowChunks.toArray >> cells) |> List.ofArray)
           "rowGroups", ints (RowChunks.toArray s.RowGroups)
           "groupMembers", groupMembersJson (RowChunks.toArray s.Tokens) s.GroupMembers
           "groupAggs", listRows s.GroupAggs
           "sortOrders",
           JArr(
               s.SortOrders
               |> Map.toList
               |> List.map (fun (step, (arrived, produced)) ->
                   JObj [ "step", JInt step; "arrived", ints arrived; "produced", ints produced ])
           )
           "joinKeys",
           JArr(
               s.JoinKeys
               |> Map.toList
               |> List.map (fun (step, keys) -> JObj [ "step", JInt step; "keys", listRows (Array.ofList keys) ])
           )
           "footprint",
           JObj
               [ "sourceRows", JInt s.Footprint.SourceRows
                 "resultRows", JInt s.Footprint.ResultRows
                 "recompute", recomputeJson s.Footprint.Recompute ]
           "groupOrder", StateWire.stringsJson s.GroupOrder
           "tailCells", JArr(s.TailCells |> Array.map (RowChunks.toArray >> cells) |> List.ofArray)
           "sourceExact", JStr(StateWire.boolsText s.SourceExact)
           "groupRows", StateWire.matrixJson s.GroupRows
           "windowRuns",
           JArr(
               s.WindowRuns
               |> Map.toList
               |> List.map (fun (step, run) -> JObj(("step", JInt step) :: windowRunMembers run))
           ) ]
         @ chunks
         @ fit)

    /// A JSON object's canonical text from its members' canonical texts: the members in Ordinal
    /// order of their names, which are plain ASCII words here and need no escape. What
    /// `Canonical.write Rendering.CrossHost` writes for the same object, assembled so a large member is rendered once.
    let private objectText (members: (string * string) list) : string =
        let sb = System.Text.StringBuilder()
        sb.Append('{') |> ignore

        members
        |> List.sortWith (fun (a, _) (b, _) -> System.String.CompareOrdinal(a, b))
        |> List.iteri (fun i (name, text) ->
            if i > 0 then
                sb.Append(',') |> ignore

            sb.Append('"').Append(name).Append("\":").Append(text) |> ignore)

        sb.Append('}').ToString()

    /// The wire format's version. A reader refuses any other. Version 2 (Phase 357) is the packed
    /// form; version 1, one JSON value per cell, was never released and is not read.
    let private version = 2

    let private documentTag = "incrementalState"

    // The document is one fixed frame around its body: `{"$type":"incrementalState","body":`, the
    // body's canonical text, `,"digest":"`, the 64 hex digits of the body's SHA-256, and `"}`.
    let private documentPrefix = "{\"$type\":\"" + documentTag + "\",\"body\":"
    let private digestPrefix = ",\"digest\":\""
    let private documentSuffix = "\"}"
    let private digestLength = 64

    let private encodeWith (detached: bool) (s: IncrementalEval) : Result<string, ColumnError> =
        if s.Stale.IsSome then
            Error(
                Malformed
                    "incremental state: this state was decoded over a source it was not built for and holds no caches; refresh it before encoding it"
            )
        else
            let render (name: string, v: JVal) : Result<string * string, ColumnError> =
                match Canonical.tryWrite Rendering.CrossHost v with
                | Ok text -> Ok(name, text)
                | Error m -> Error(Malformed("incremental state: " + name + ": " + m))

            let rec renderAll (acc: (string * string) list) (members: (string * JVal) list) =
                match members with
                | [] -> Ok(List.rev acc)
                | m :: rest ->
                    match render m with
                    | Ok text -> renderAll (text :: acc) rest
                    | Error e -> Error e

            // The source is rendered once: its text is the fingerprint's pre-image and, where the
            // encoding carries it, the member itself.
            StateWire.tableText s.Source.Value
            |> Result.bind (fun sourceText ->
                renderAll [] (stateMembers s)
                |> Result.map (fun members ->
                    let pipelineKey =
                        if s.PipelineKey <> "" then
                            s.PipelineKey
                        else
                            StateWire.pipelineHash s.Pipeline

                    let key =
                        objectText
                            [ "pipeline", "\"" + pipelineKey + "\""
                              "source", "\"" + StateWire.sha256Hex sourceText + "\"" ]

                    let state =
                        objectText (
                            if detached then
                                members
                            else
                                ("source", sourceText) :: members
                        )

                    let body = objectText [ "version", string version; "key", key; "state", state ]

                    // The document's three members in Ordinal order around the body's own text, so
                    // the digest is over the bytes that are stored.
                    documentPrefix + body + digestPrefix + StateWire.sha256Hex body + documentSuffix))

    /// The canonical wire string for a state, CARRYING its source: self-contained, so `decode`
    /// needs nothing else. Refuses, as a `Malformed`, a state holding a string that is not
    /// well-formed UTF-16 (which has no canonical rendering of its own), and a state `decodeOver`
    /// returned over a source it was not built for.
    let encode (state: IncrementalEval) : Result<string, ColumnError> = encodeWith false state

    /// `encode` WITHOUT the source: the encoding carries the source's fingerprint in its key and
    /// the consumer, which holds the source anyway, supplies it again to `decodeOver`. Smaller by
    /// the source's own size.
    let encodeDetached (state: IncrementalEval) : Result<string, ColumnError> = encodeWith true state

    // ---- decode ----

    type private ResultBuilder() =
        member _.Bind(m: Result<'a, ColumnError>, f: 'a -> Result<'b, ColumnError>) : Result<'b, ColumnError> =
            Result.bind f m

        member _.Return(v: 'a) : Result<'a, ColumnError> = Ok v
        member _.ReturnFrom(m: Result<'a, ColumnError>) : Result<'a, ColumnError> = m

    let private res = ResultBuilder()

    let private tryField (name: string) (el: JVal) : JVal option =
        match el with
        | JObj fields -> fields |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd
        | _ -> None

    let private field (name: string) (el: JVal) : Result<JVal, ColumnError> =
        match el with
        | JObj _ ->
            match tryField name el with
            | Some v -> Ok v
            | None -> Error(MissingField name)
        | _ -> Error(MalformedShape("incremental state: expected an object carrying '" + name + "'"))

    let private strOf (el: JVal) : Result<string, ColumnError> =
        match el with
        | JStr s -> Ok s
        | _ -> Error(MalformedShape "incremental state: expected a string")

    let private intOf (el: JVal) : Result<int, ColumnError> =
        match el with
        | JInt i -> Ok i
        | _ -> Error(MalformedShape "incremental state: expected an int")

    /// Every item through `f`, into an array, stopping at the first refusal. A loop, so a
    /// million-item array costs no stack.
    let private items (f: JVal -> Result<'b, ColumnError>) (el: JVal) : Result<'b[], ColumnError> =
        match el with
        | JArr xs ->
            let out = ResizeArray<'b>()
            let mutable failed = None
            let mutable rest = xs

            while failed.IsNone && not (List.isEmpty rest) do
                match f (List.head rest) with
                | Ok v -> out.Add v
                | Error e -> failed <- Some e

                rest <- List.tail rest

            match failed with
            | Some e -> Error e
            | None -> Ok(out.ToArray())
        | _ -> Error(MalformedShape "incremental state: expected an array")

    let private at (name: string) (f: JVal -> Result<'b, ColumnError>) (el: JVal) : Result<'b, ColumnError> =
        field name el |> Result.bind f

    /// A run of cells, or the absent slot as the null reference it was encoded from.
    let private cellsOf (unreached: bool) (el: JVal) : Result<Cell[], ColumnError> =
        match el with
        | JObj [] -> Ok(Unchecked.defaultof<Cell[]>)
        | _ -> StateWire.runOf unreached el

    let private cellListOf (el: JVal) : Result<Cell list, ColumnError> =
        match el with
        | JObj [] -> Ok(Unchecked.defaultof<Cell list>)
        | _ -> StateWire.runOf false el |> Result.map List.ofArray

    let private intsOf (el: JVal) : Result<int[], ColumnError> =
        match el with
        | JStr text -> StateWire.intsOf text
        | _ -> Error(MalformedShape "incremental state: expected a run of ints")

    /// Matrix rows back as lists, a row the state held no list for as the null reference.
    let private listRowsOf (el: JVal) : Result<Cell list[], ColumnError> =
        StateWire.matrixOf el
        |> Result.map (
            Array.map (fun r ->
                if isNull (box r) then
                    Unchecked.defaultof<Cell list>
                else
                    List.ofArray r)
        )

    let private typeOf (el: JVal) : Result<ColumnType, ColumnError> =
        strOf el
        |> Result.bind (fun tag ->
            match ColumnType.ofTag tag with
            | Some ty -> Ok ty
            | None -> Error(UnknownType(tag, ColumnType.all)))

    let private schemaOf (el: JVal) : Result<Schema, ColumnError> =
        el
        |> items (fun entry ->
            match entry with
            | JArr [ JStr name; ty ] -> typeOf ty |> Result.map (Field.create name)
            | JObj _ -> ColumnCodec.decodeField entry
            | _ -> Error(MalformedShape "incremental state: a schema entry is [name, type] or a field document"))
        |> Result.map List.ofArray

    let private tableOf (el: JVal) : Result<Table, ColumnError> =
        res {
            let! schema = el |> at "schema" schemaOf

            let! columns =
                el
                |> at
                    "columns"
                    (items (fun c ->
                        res {
                            let! name = c |> at "name" strOf
                            let! ty = c |> at "type" typeOf
                            let! cs = c |> at "cells" (StateWire.runOf false)

                            return Vec.columnOfCells (Field.create name ty) (List.ofArray cs)
                        }))

            return
                { Schema = schema
                  Columns = List.ofArray columns }
        }

    let private tagged (el: JVal) : Result<string, ColumnError> = el |> at "$type" strOf

    let private defectTags =
        [ "emptyScheme"
          "emptyRowKey"
          "negativeOrdinal"
          "duplicateRow"
          "mixedAddressing"
          "emptyColumnName"
          "duplicateInvalidatedColumn"
          "schemeMismatch"
          "missingIdentity"
          "duplicateIdentity" ]

    let private defectOf (el: JVal) : Result<DeltaDefect, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "emptyScheme" -> return EmptyScheme
            | "emptyRowKey" -> return EmptyRowKey
            | "negativeOrdinal" ->
                let! i = el |> at "index" intOf
                return NegativeOrdinal i
            | "duplicateRow" ->
                let! r = el |> at "row" strOf
                return DuplicateRow r
            | "mixedAddressing" ->
                let! s = el |> at "scheme" strOf
                let! r = el |> at "row" strOf
                return MixedAddressing(s, r)
            | "emptyColumnName" -> return EmptyColumnName
            | "duplicateInvalidatedColumn" ->
                let! n = el |> at "name" strOf
                return DuplicateInvalidatedColumn n
            | "schemeMismatch" ->
                let! l = el |> at "left" strOf
                let! r = el |> at "right" strOf
                return SchemeMismatch(l, r)
            | "missingIdentity" ->
                let! s = el |> at "scheme" strOf
                let! i = el |> at "index" intOf
                return MissingIdentity(s, i)
            | "duplicateIdentity" ->
                let! s = el |> at "scheme" strOf
                let! k = el |> at "key" strOf
                return DuplicateIdentity(s, k)
            | other -> return! Error(WireRefusal.unknownTag (other, defectTags))
        }

    let private reasonTags =
        [ "stepNotRowLocal"
          "aggregateStepNotLast"
          "deltaIsFullRefresh"
          "ordinalAddressing"
          "sourceSchemaMoved"
          "envChanged"
          "pipelineChanged"
          "rowIdentityUnusable"
          "unresolvedSlotParam"
          "windowFrameUnbounded"
          "joinNotRowPreserving"
          "aggregateStepRepeated"
          "fitInputNotMaintained" ]

    let private reasonOf (el: JVal) : Result<FallBackReason, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "stepNotRowLocal" ->
                let! v = el |> at "verb" strOf
                return StepNotRowLocal v
            | "aggregateStepNotLast" ->
                let! v = el |> at "verb" strOf
                return AggregateStepNotLast v
            | "deltaIsFullRefresh" -> return DeltaIsFullRefresh
            | "ordinalAddressing" -> return OrdinalAddressing
            | "sourceSchemaMoved" -> return SourceSchemaMoved
            | "envChanged" -> return EnvChanged
            | "pipelineChanged" -> return PipelineChanged
            | "rowIdentityUnusable" ->
                let! d = el |> at "defect" defectOf
                return RowIdentityUnusable d
            | "unresolvedSlotParam" ->
                let! v = el |> at "verb" strOf
                let! p = el |> at "param" strOf
                return UnresolvedSlotParam(v, p)
            | "windowFrameUnbounded" ->
                let! fn = el |> at "fn" strOf
                return WindowFrameUnbounded fn
            | "joinNotRowPreserving" ->
                let! kind = el |> at "kind" strOf
                return JoinNotRowPreserving kind
            | "aggregateStepRepeated" ->
                let! v = el |> at "verb" strOf
                return AggregateStepRepeated v
            | "fitInputNotMaintained" ->
                let! v = el |> at "verb" strOf
                return FitInputNotMaintained v
            | other -> return! Error(WireRefusal.unknownTag (other, reasonTags))
        }

    let private recomputeTags =
        [ "primed"
          "reusedPrior"
          "rowsRecomputed"
          "groupsRecomputed"
          "fullRecompute" ]

    let private recomputeOf (el: JVal) : Result<Recompute, ColumnError> =
        res {
            let! tag = tagged el

            match tag with
            | "reusedPrior" -> return ReusedPrior
            | "primed" ->
                let! n = el |> at "rowsEvaluated" intOf
                return Primed n
            | "rowsRecomputed" ->
                let! n = el |> at "rowsEvaluated" intOf
                return RowsRecomputed n
            | "groupsRecomputed" ->
                let! n = el |> at "rowsEvaluated" intOf
                let! g = el |> at "groupsRecomputed" intOf
                return GroupsRecomputed(n, g)
            | "fullRecompute" ->
                let! n = el |> at "rowsEvaluated" intOf
                let! reason = el |> at "reason" reasonOf
                return FullRecompute(n, reason)
            | other -> return! Error(WireRefusal.unknownTag (other, recomputeTags))
        }

    let private windowRunOf (el: JVal) : Result<int * WindowRun, ColumnError> =
        res {
            let! step = el |> at "step" intOf
            let! cols = el |> at "cols" schemaOf
            let! arrival = el |> at "arrival" intsOf
            let! perm = el |> at "perm" intsOf
            let! bounds = el |> at "bounds" intsOf
            let! keys = el |> at "keys" StateWire.matrixOf
            let! column = el |> at "column" cellListOf

            let! out =
                el
                |> at "out" (fun o ->
                    res {
                        let! tag = o |> at "$type" strOf

                        match tag with
                        | "floats" ->
                            let! present = o |> at "present" (strOf >> Result.bind StateWire.boolsOf)

                            let! values = o |> at "values" (strOf >> Result.bind (StateWire.floatsOf present.Length))

                            return RunFloats(values, present)
                        | "ints" ->
                            let! values = o |> at "values" intsOf
                            return RunInts values
                        | "cells" ->
                            let! values = o |> at "values" (cellsOf true)
                            return RunCells values
                        | other -> return! Error(WireRefusal.unknownTag (other, [ "floats"; "ints"; "cells" ]))
                    })

            return
                step,
                { Cols = cols
                  Arrival = arrival
                  Perm = perm
                  Bounds = bounds
                  Keys = keys
                  Out = out
                  Column = lazy column }
        }

    /// The alignments the walk indexes by. A state the encoder wrote holds them all; an encoding
    /// that does not is refused here rather than met as an out-of-range read inside a refresh.
    /// Phase 451 — a decoded step's cells as the chunked cache the state holds; an absent step stays
    /// absent, for `misaligned` to read as it read the flat array.
    let private chunkedOrAbsent (a: Cell[]) : RowChunks<Cell> =
        if isNull a then null else RowChunks.ofArray a

    let private misaligned (s: IncrementalEval) : string option =
        let rows = s.Tokens.Length
        let groups = s.GroupOrder.Length
        let slots = max rows groups
        let absentOr (n: int) (a: RowChunks<Cell>) = isNull a || a.Length = n

        let within (bound: int) (xs: int[]) =
            xs |> Array.forall (fun i -> i >= 0 && i < bound)

        if not (s.StepCells |> Array.forall (absentOr rows)) then
            Some "a step's cached cells are not aligned with the row tokens"
        elif not (s.TailCells |> Array.forall (absentOr groups)) then
            Some "a tail step's cached cells are not aligned with the group order"
        elif s.RowGroups.Length <> 0 && s.RowGroups.Length <> rows then
            Some "the row-to-group index is not aligned with the row tokens"
        elif not (s.RowGroups |> RowChunks.forall (fun g -> g >= -1 && g < groups)) then
            Some "the row-to-group index names a group the group order does not hold"
        elif
            s.GroupMembers.Length <> groups
            || s.GroupAggs.Length <> groups
            || s.GroupRows.Length <> groups
        then
            Some "the group caches are not aligned with the group order"
        elif
            not (
                s.SortOrders
                |> Map.forall (fun _ (arrived, produced) -> within slots arrived && within slots produced)
            )
        then
            Some "a cached sort order names a slot the state does not hold"
        elif
            not (
                s.WindowRuns
                |> Map.forall (fun _ run ->
                    let written =
                        match run.Out with
                        | RunFloats(values, present) ->
                            values.Length = run.Perm.Length && present.Length = run.Perm.Length
                        | RunInts values -> values.Length = run.Perm.Length
                        | RunCells values -> not (isNull (box values)) && values.Length = run.Perm.Length

                    written
                    && within slots run.Arrival
                    && within slots run.Perm
                    && run.Bounds |> Array.forall (fun b -> b >= 0 && b <= run.Perm.Length))
            )
        then
            Some "a cached window run is not aligned with the frame it was made over"
        elif
            s.SourceExact.Length <> 0
            && s.SourceExact.Length <> List.length s.Source.Value.Schema
        then
            Some "the source-column record is not aligned with the source's schema"
        elif
            rows > 0
            && s.SourceExact.Length <> 0
            && (List.zip s.Source.Value.Schema (List.ofArray s.SourceExact)
                |> List.exists (fun (field, exact) ->
                    exact
                    && (match Table.tryColumn field.Name s.Source.Value with
                        | Some c -> Column.length c <> rows
                        | None -> true)))
        then
            Some "the source-column record claims a column the source does not hold in full"
        else
            None

    /// The groups' member lists from `groupMembersJson`'s counts, members and literals.
    let private groupMembersOf (tokens: string[]) (g: JVal) : Result<string list[], ColumnError> =
        let build (counts: int[]) (members: int[]) (literals: string[]) =
            let out = Array.zeroCreate<string list> counts.Length
            let mutable next = 0
            let mutable literal = 0
            let mutable failed = false

            for c in 0 .. counts.Length - 1 do
                let count = counts[c]

                if failed || count < -1 || next + max count 0 > members.Length then
                    failed <- true
                elif count >= 0 then
                    let group = Array.zeroCreate<string> count

                    for k in 0 .. count - 1 do
                        let i = members[next + k]

                        if i >= 0 && i < tokens.Length then
                            group[k] <- tokens[i]
                        elif i = -1 && literal < literals.Length then
                            group[k] <- literals[literal]
                            literal <- literal + 1
                        else
                            failed <- true

                    out[c] <- List.ofArray group
                    next <- next + count

            if failed || next <> members.Length || literal <> literals.Length then
                Error(
                    MalformedShape
                        "incremental state: a group member is a row token's index or the next of the literals, as many as the counts say"
                )
            else
                Ok out

        res {
            let! counts = g |> at "counts" intsOf
            let! members = g |> at "members" intsOf
            let! literals = g |> at "literals" StateWire.stringsOf
            return! build counts members literals
        }

    /// Phase 592 — `fitJson`'s inverse: every member index a row token's, every accumulator one
    /// `RegressionWire` reads.
    let private fitOf (tokens: string[]) (el: JVal) : Result<DataFrame.FitMemo, ColumnError> =
        res {
            let! layout = el |> at "layout" strOf

            let! groups =
                el
                |> at
                    "groups"
                    (items (fun g ->
                        res {
                            let! token = g |> at "token" strOf
                            let! members = g |> at "members" intsOf

                            let! acc =
                                g
                                |> at "acc" (fun a ->
                                    RegressionWire.accumulatorOfJson a
                                    |> Result.mapError (fun e ->
                                        MalformedShape("incremental state: fit: " + e.Message)))

                            if members |> Array.forall (fun i -> i >= 0 && i < tokens.Length) then
                                return token, (members |> Array.map (fun i -> tokens[i]), acc)
                            else
                                return!
                                    Error(MalformedShape "incremental state: a fit member is the index of a row token")
                        }))

            return
                { DataFrame.FitMemo.Layout = layout
                  DataFrame.FitMemo.Groups = Map.ofArray groups }
        }

    let private stateOf
        (supplied: Table option)
        (key: IncrementalStateKey)
        (st: JVal)
        : Result<IncrementalEval, ColumnError> =
        res {
            let! scheme = st |> at "scheme" strOf
            let! pipeline = st |> at "pipeline" DataFrameCodec.decodePipelineJson
            let! planned = st |> at "planned" DataFrameCodec.decodePipelineJson

            let! env =
                st
                |> at
                    "env"
                    (items (fun entry ->
                        match entry with
                        | JArr [ JStr name; c ] -> StateWire.cellOfJson false c |> Result.map (fun v -> name, v)
                        | _ -> Error(MalformedShape "incremental state: an env entry is [name, cell]")))

            let! output = st |> at "output" tableOf

            let! carried =
                match tryField "source" st with
                | Some t -> tableOf t |> Result.map Some
                | None -> Ok None

            let! tokens = st |> at "tokens" StateWire.stringsOf
            let! stepCells = st |> at "stepCells" (items (cellsOf true))
            let! rowGroups = st |> at "rowGroups" intsOf

            let! groupMembers = st |> at "groupMembers" (groupMembersOf tokens)

            let! groupAggs = st |> at "groupAggs" listRowsOf

            let! sortOrders =
                st
                |> at
                    "sortOrders"
                    (items (fun o ->
                        res {
                            let! step = o |> at "step" intOf
                            let! arrived = o |> at "arrived" intsOf
                            let! produced = o |> at "produced" intsOf
                            return step, (arrived, produced)
                        }))

            let! joinKeys =
                st
                |> at
                    "joinKeys"
                    (items (fun j ->
                        res {
                            let! step = j |> at "step" intOf
                            let! keys = j |> at "keys" listRowsOf
                            return step, List.ofArray keys
                        }))

            let! footprint =
                st
                |> at "footprint" (fun f ->
                    res {
                        let! sourceRows = f |> at "sourceRows" intOf
                        let! resultRows = f |> at "resultRows" intOf
                        let! recompute = f |> at "recompute" recomputeOf

                        return
                            { SourceRows = sourceRows
                              ResultRows = resultRows
                              Recompute = recompute }
                    })

            let! groupOrder = st |> at "groupOrder" StateWire.stringsOf
            let! tailCells = st |> at "tailCells" (items (cellsOf true))
            let! sourceExact = st |> at "sourceExact" (strOf >> Result.bind StateWire.boolsOf)
            let! groupRows = st |> at "groupRows" StateWire.matrixOf
            let! windowRuns = st |> at "windowRuns" (items windowRunOf)

            let! chunksTouched =
                match tryField "chunksTouched" st with
                | Some n -> intOf n |> Result.map Some
                | None -> Ok None

            let! fitState =
                match tryField "fit" st with
                | Some f -> fitOf tokens f
                | None -> Ok DataFrame.emptyFitMemo

            // The stored hash is what a refresh compares against, so it has to be the hash of the
            // pipeline stored beside it — of its wire form as carried, which is the string that was
            // hashed (the decoded value is that form's normal form and may encode differently).
            let! carriedPipeline = field "pipeline" st

            let! _ =
                if StateWire.sha256Hex (Canonical.write Rendering.CrossHost carriedPipeline) = key.Pipeline then
                    Ok()
                else
                    Error(
                        Malformed
                            "incremental state: the key's pipeline hash is not the hash of the pipeline it carries"
                    )

            let! source, vouched =
                match supplied, carried with
                | Some t, _ -> Ok(t, StateWire.sourceFingerprint t = key.Source)
                | None, Some t -> Ok(t, true)
                | None, None ->
                    Error(
                        Malformed
                            "incremental state: this encoding is detached (it carries its source's fingerprint and not the source); decode it with decodeOver"
                    )

            let state =
                { Plan = Incremental.plan planned
                  Pipeline = pipeline
                  Planned = planned
                  Env = Map.ofArray env
                  Scheme = scheme
                  Source = Prepared.ready source
                  Prepared = None
                  Output = Prepared.ready output
                  // Phase 451 — the flat wire arrays are chunked, so the first append after a decode
                  // already shares the prior chunks.
                  Tokens = RowChunks.ofArray tokens
                  StepCells = stepCells |> Array.map chunkedOrAbsent
                  RowGroups = RowChunks.ofArray rowGroups
                  GroupMembers = groupMembers
                  GroupAggs = groupAggs
                  SortOrders = Map.ofArray sortOrders
                  JoinKeys = Map.ofArray joinKeys
                  Footprint = footprint
                  GroupOrder = groupOrder
                  TailCells = tailCells |> Array.map chunkedOrAbsent
                  ChunkedOutput = None
                  ChunksTouched = chunksTouched
                  SourceExact = sourceExact
                  GroupRows = groupRows
                  WindowRuns = Map.ofArray windowRuns
                  PipelineKey = key.Pipeline
                  Stale = None
                  FitState = fitState }

            if vouched then
                match misaligned state with
                | Some what -> return! Error(Malformed("incremental state: " + what))
                | None -> return state
            else
                // Built over another table: no cache describes a row of this one. The state keeps
                // the result it was encoded with, holds no caches, and its next refresh evaluates
                // in full.
                return
                    { state with
                        Tokens = RowChunks.empty ()
                        StepCells = [||]
                        RowGroups = RowChunks.empty ()
                        GroupMembers = [||]
                        GroupAggs = [||]
                        SortOrders = Map.empty
                        JoinKeys = Map.empty
                        GroupOrder = [||]
                        TailCells = [||]
                        SourceExact = [||]
                        GroupRows = [||]
                        WindowRuns = Map.empty
                        FitState = DataFrame.emptyFitMemo
                        Stale = Some DeltaIsFullRefresh }
        }

    /// The body's text and its digest, where `text` is the frame `encodeWith` writes.
    let private framed (text: string) : (string * string) option =
        let tail = digestPrefix.Length + digestLength + documentSuffix.Length
        let n = text.Length

        if
            n >= documentPrefix.Length + tail
            && text.Substring(0, documentPrefix.Length) = documentPrefix
            && text.Substring(n - tail, digestPrefix.Length) = digestPrefix
            && text.Substring(n - documentSuffix.Length) = documentSuffix
        then
            Some(
                text.Substring(documentPrefix.Length, n - documentPrefix.Length - tail),
                text.Substring(n - documentSuffix.Length - digestLength, digestLength)
            )
        else
            None

    let private decodeWith (supplied: Table option) (text: string) : Result<IncrementalEval, ColumnError> =
        match framed text with
        | None ->
            // Not the frame. Say which kind of not: not JSON at all, another document, or this
            // document in a spelling the encoder does not write.
            match WireText.read text with
            | Error e -> Error e
            | Ok doc ->
                tagged doc
                |> Result.bind (fun tag ->
                    if tag <> documentTag then
                        Error(WireRefusal.unknownTag (tag, [ documentTag ]))
                    else
                        Error(
                            Malformed
                                "incremental state: the document is not in the canonical form the encoder writes; the encoding is damaged"
                        ))
        | Some(bodyText, digest) ->
            // The digest is over the stored bytes, so it is checked before anything is parsed.
            if StateWire.sha256Hex bodyText <> digest then
                Error(Malformed "incremental state: the digest is not the digest of the body; the encoding is damaged")
            else
                match WireText.read bodyText with
                | Error e -> Error e
                | Ok body ->
                    res {
                        let! v = body |> at "version" intOf

                        let! _ =
                            if v = version then
                                Ok()
                            else
                                Error(
                                    Malformed(
                                        "incremental state: version "
                                        + string v
                                        + " is not one this reader holds (it reads version "
                                        + string version
                                        + ")"
                                    )
                                )

                        let! key =
                            body
                            |> at "key" (fun k ->
                                res {
                                    let! p = k |> at "pipeline" strOf
                                    let! s = k |> at "source" strOf
                                    return { Pipeline = p; Source = s }
                                })

                        let! st = field "state" body
                        return! stateOf supplied key st
                    }

    /// Decode a state from an encoding that CARRIES its source (`encode`). The state reads as the
    /// one that was encoded — `Incremental.result`, `footprint`, `source`, `strategy` and `plan'`
    /// answer alike — and a refresh from it equals a refresh from the original, cell for cell and
    /// in footprint. A damaged or truncated encoding, one of another version, and a detached one
    /// (which needs `decodeOver`) are each refused.
    let decode (text: string) : Result<IncrementalEval, ColumnError> = decodeWith None text

    /// Decode a state over the source the consumer holds — the reading of a detached encoding
    /// (`encodeDetached`), and of a carrying one where the consumer wants its own table object to
    /// be the state's source. `source` is the table the state was last evaluated against: the
    /// `before` the next delta describes the change from.
    ///
    /// The source is held to the key. Where its fingerprint is the key's, the state is the one
    /// that was encoded, over this table. Where it is not, the state was built over another table
    /// and can vouch for no row of this one: the decode still succeeds, the state holds no caches
    /// (`Incremental.result` remains the result it was encoded with, which is not a result over
    /// this table), and its next refresh evaluates in full and reports `DeltaIsFullRefresh`.
    let decodeOver (source: Table) (text: string) : Result<IncrementalEval, ColumnError> = decodeWith (Some source) text
