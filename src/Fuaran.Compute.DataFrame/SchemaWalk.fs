namespace Fuaran.Compute

open Fuaran.Core
// This namespace again, last: the files before this one declare names the opens above also carry (an
// `EvalError` case is a `QueryError` one where a host compiles the substrate's sources beside these), and a
// declaration took precedence over an open while the two shared one file (Phase 736, `D736.1`).
open Fuaran.Compute

// The static output-schema walk over a pipeline and the knowledge it carries (`Exactness`, `ColumnKnowledge`,
// `SchemaKnowledge`, `SchemaWalk`). Moved out of `DataFrame.fs` unchanged by Phase 736 (`D736.1`); after it in the
// compile order, because the walk types a step through the evaluator's own rules (`DataFrame.derivedColumnType`,
// `DataFrame.aggregateUnit`, `DataFrame.Planner`, ...).

// ============================================================================
//  Phase 112 — the STATIC output-schema walk over a `Transform` pipeline.
//
//  A consumer needs a pipeline's OUTPUT columns without evaluating it: a UI
//  tier's grid validator refusing a field no step can produce, a planner sizing
//  a result, a domain checking a reader against its producer. `Transform` is
//  data, so the answer is derivable from the input schema alone — and deriving
//  it in a CONSUMER is where it goes wrong, because the next verb this package
//  admits silently invalidates a copy nobody recompiles.
//
//  ── Why a static walk can answer this, and where it stops ───────────────────
//  The verb set is a closed DU, the expression algebra is a closed DU, and
//  neither carries code. So the walk ENUMERATES; it does not analyse, and there
//  is no fixpoint to reach. What it cannot do is see VALUES, and three shapes
//  genuinely depend on them:
//
//    Derive    the output column's NAME is declared, but its TYPE is inferred
//              from the cells the expression produced. So the column is known to
//              exist with an unknown type — not guessed at from the expression,
//              because a guess that disagreed with the evaluator would be worse
//              than no answer.
//    Pivot     the output's value columns are NAMED BY THE DATA — one per
//              distinct present value in the `on` column. The index columns are
//              known; the rest are not even countable.
//    Ref       a named source's rows are resolved by the host (the wire carries
//              the name, never the data), so its schema is whatever the caller
//              declares — and nothing at all when it declares none.
//
//  `SchemaKnowledge` carries that distinction in its SHAPE rather than in a
//  comment: `Closed` means these columns and no others, and it is the ONLY case
//  from which "that column is absent" can be concluded. `AtLeast` means these
//  columns are present and the walk cannot name the rest, so it can confirm a
//  reader but never refute one. A check that cannot refute reports itself as
//  underivable and produces no finding.
//
//  ── The evaluator is the oracle ────────────────────────────────────────────
//  Every case below mirrors what `DataFrame`'s evaluator does to a frame's
//  columns, and `Conformance.schemaWalkLaws` certifies the agreement over
//  generated pipelines rather than leaving it to review. Two places where the
//  mirror is easy to get wrong, and is deliberate here:
//
//    * `Window` APPENDS its output column, it does not upsert. A window whose
//      `As` names an existing column is REFUSED by the evaluator (Phase 450,
//      D28); the walk carries no refusal verdict, as for an unknown key (D26),
//      so it still appends, and a repeated name in a walk's answer marks a
//      pipeline the evaluator refuses rather than a shape anyone receives.
//    * `Derive` UPSERTS (retype in place, position kept), because that is what
//      the evaluator does with a name it already carries.
//
//  FORWARD-COUPLING: a new `Transform` verb, a new `JoinKind`, a new `WindowFn`
//  or a new `AggFn` extends the matches below — all four are closed DUs matched
//  with NO catch-all, so the compiler stops a new verb here rather than letting
//  it drift in a consumer. That is the whole reason this lives beside the
//  evaluator instead of downstream of it.
//
//  FSharp.Core only, Fable-clean; evaluates nothing and allocates no table.
// ============================================================================

/// How exact a column's bytes are across hosts (Phase 557, `DECISIONS.md` D43; D54). `Pinned`: every
/// conformant host computes the same bits, so the cross-host law compares the column byte for byte —
/// every scalar function of the evaluator is pinned since Phase 594, `Exp`, `Ln`, `Log10` and a
/// float-exponent `Pow` included. `HostRounded`: the column's lineage passes through a value its
/// caller declares host-rounded (an input column marked so with `ColumnKnowledge.withExactness`, the
/// seam a registered host function stands on), so two hosts agree within a stated ulp bound and the
/// law compares the column in ulps. Within ONE host a `HostRounded` column is as deterministic as any
/// other: repeated, reordered and incremental evaluation answer the same bytes.
[<RequireQualifiedAccess>]
type Exactness =
    | Pinned
    | HostRounded

/// A discrete decision a host-rounded value reaches (Phase 557, D43 choice (c)): a `Filter`'s
/// predicate, a `GroupBy` / `Join` / `Distinct` / set-verb / pivot key, a `Sort` or window key, a
/// `Round` / `Floor` / `Ceil` / `Rounded`, or a `Cast` to an int or a decimal. Each is ADMITTED and
/// REPORTED, never refused: two hosts a last ulp apart can decide it differently, so the cross-host
/// law promises its tolerance only where the mark reaches no such decision. `Step` is the step's
/// index in the pipeline, `Verb` the decision's kind, and `Operand` the host-rounded column the
/// decision reads — or the name of a call the walk could not expand. Since Phase 594 (D54) no scalar
/// function of the evaluator produces such a value; a pipeline over pinned inputs reports none.
type HostRoundedDecision =
    { Step: int
      Verb: string
      Operand: string }

/// What the static walk knows about ONE output column. The name is always known — every verb that
/// adds a column declares its name — and the type is not always, which is why only one of the two
/// is an option.
type ColumnKnowledge =
    {
        Name: string
        /// `None` where the column exists but its type is decidable only from the DATA. A `Derive`'s
        /// type is inferred from the cells its expression produced, so it is `None` however simple
        /// the expression looks.
        Type: ColumnType option
        /// The unit the column carries (Phase 429, `DECISIONS.md` D29): the input field's through the
        /// verbs that keep a column, the unit the check derives for a derive, the source's for an
        /// aggregate or a window that keeps it, none for a count or a rank. `None` is "states none",
        /// never "unknown": a unit is a fact of the schema, so the walk always decides it.
        Unit: UnitOfMeasure option
        /// The field's label, where the verb keeps the field (Phase 429): a column a verb produced
        /// carries none.
        Label: string option
        /// The field's description, on the same rule.
        Description: string option
        /// The field's extension metadata, on the same rule.
        Ext: Map<string, string>
        /// How exact the column's bytes are across hosts (Phase 557, D43; D54): an input field is
        /// `Pinned`; a column a verb computes is `HostRounded` exactly when a column so marked is in
        /// its lineage, and the verbs that keep or combine columns carry the mark along.
        Exactness: Exactness
    }

/// Builders over `ColumnKnowledge` (Phase 429): construct through these, so the next metadata member
/// is an addition here and not a break at every literal.
module ColumnKnowledge =

    /// A column of the given name and type knowledge, stating no metadata — what a verb's own column
    /// is until a rule says otherwise.
    let named (name: string) (ty: ColumnType option) : ColumnKnowledge =
        { Name = name
          Type = ty
          Unit = None
          Label = None
          Description = None
          Ext = Map.empty
          Exactness = Exactness.Pinned }

    /// What a schema's field states: its type, and every metadatum. An input column is pinned: its
    /// bytes are the caller's.
    let ofField (f: Field) : ColumnKnowledge =
        { Name = f.Name
          Type = Some f.Type
          Unit = f.Unit
          Label = f.Label
          Description = f.Description
          Ext = f.Ext
          Exactness = Exactness.Pinned }

    /// The same knowledge under a unit.
    let withUnit (u: UnitOfMeasure option) (c: ColumnKnowledge) : ColumnKnowledge = { c with Unit = u }

    /// The same knowledge under an exactness mark (Phase 557).
    let withExactness (x: Exactness) (c: ColumnKnowledge) : ColumnKnowledge = { c with Exactness = x }

    /// The mark two columns' values combine into: host-rounded where either is.
    let joinExactness (a: Exactness) (b: Exactness) : Exactness =
        match a, b with
        | Exactness.Pinned, Exactness.Pinned -> Exactness.Pinned
        | _ -> Exactness.HostRounded

    /// The same knowledge under another name — a projection's rename, a join's suffix.
    let renamed (name: string) (c: ColumnKnowledge) : ColumnKnowledge = { c with Name = name }

    /// The field this knowledge states, under `ty` where its own type is undecided: the shape a
    /// reader that needs a `Schema` (the typer, the unit check) is handed.
    let toFieldAs (ty: ColumnType) (c: ColumnKnowledge) : Field =
        let f = Field.create c.Name (defaultArg c.Type ty)

        let f =
            match c.Unit with
            | Some u -> Field.withUnit u f
            | None -> f

        let f =
            match c.Label with
            | Some l -> Field.withLabel l f
            | None -> f

        let f =
            match c.Description with
            | Some d -> Field.withDescription d f
            | None -> f

        c.Ext |> Map.fold (fun f k v -> Field.withExt k v f) f

    /// The field this knowledge states, where its type is decided.
    let toField (c: ColumnKnowledge) : Field option =
        c.Type |> Option.map (fun ty -> toFieldAs ty c)

/// What a static walk knows about a pipeline's output columns (Phase 112).
///
/// Two cases, not three: `AtLeast([], reason)` already says "nothing is known", so a separate
/// opaque case would be a second spelling of one state — and a state with two spellings is one a
/// check eventually gets wrong.
[<RequireQualifiedAccess>]
type SchemaKnowledge =
    /// The column set is CLOSED: these columns, in this order, and no others. **The only case that
    /// supports a negative verdict** — an absence is a fact here and an ignorance everywhere else.
    | Closed of columns: ColumnKnowledge list
    /// These columns are present; the walk cannot name what else might be. A reader can still be
    /// CONFIRMED against it and can never be REFUTED, and the reason names what cost the walk its
    /// certainty.
    | AtLeast of columns: ColumnKnowledge list * reason: string

/// The static output-schema walk (Phase 112) — `Transform`'s schema semantics, derived without
/// evaluating anything. See the block comment above for what it can and cannot know.
///
/// (Named `SchemaWalk` rather than `Schema`: `Fuaran.Core` already publishes a `Schema` type
/// abbreviation and a `Schema` module of schema-level operations beside it, and a second module of
/// that name in one namespace does not compile.)
module SchemaWalk =

    /// No named source declared. The default, and honest: a walk over a `Ref` under it derives
    /// nothing about that source and says which name it could not resolve.
    ///
    /// Public again since `0.22.0` (Phase 129). `0.19.0` narrowed it to `internal` as one of
    /// thirty-one members a caller-count sweep found unreferenced; it had a caller the sweep could
    /// not see, and the narrowing entry in `STABILITY.md` invited exactly this correction.
    let noSources: string -> Schema option = fun _ -> None

    /// Declared source schemas as a map — the ordinary caller-side lookup, lifted so a caller
    /// holding a `Map` does not write the lambda.
    let ofMap (sources: Map<string, Schema>) : string -> Schema option = fun name -> Map.tryFind name sources

    // ---- reading the knowledge ----

    /// The columns the walk can name, whichever case it is in.
    let columns (knowledge: SchemaKnowledge) : ColumnKnowledge list =
        match knowledge with
        | SchemaKnowledge.Closed cols -> cols
        | SchemaKnowledge.AtLeast(cols, _) -> cols

    /// The named columns, in schema order.
    let names (knowledge: SchemaKnowledge) : string list = columns knowledge |> List.map _.Name

    /// True when the column set is closed, so an absence is a fact rather than an ignorance.
    let isClosed (knowledge: SchemaKnowledge) : bool =
        match knowledge with
        | SchemaKnowledge.Closed _ -> true
        | SchemaKnowledge.AtLeast _ -> false

    /// Why the walk lost its certainty, where it did.
    let reason (knowledge: SchemaKnowledge) : string option =
        match knowledge with
        | SchemaKnowledge.Closed _ -> None
        | SchemaKnowledge.AtLeast(_, r) -> Some r

    /// The declared type of a named column: `None` both when the column is absent and when it is
    /// present with an undecidable type. The two are different facts, and a caller that needs to
    /// tell them apart asks `has` as well.
    let typeOf (name: string) (knowledge: SchemaKnowledge) : ColumnType option =
        columns knowledge |> List.tryFind (fun c -> c.Name = name) |> Option.bind _.Type

    /// True when the walk can SEE this column. False on an `AtLeast` means "not visible", never
    /// "absent" — refuting a reader is sound only under `isClosed`.
    let has (name: string) (knowledge: SchemaKnowledge) : bool =
        columns knowledge |> List.exists (fun c -> c.Name = name)

    /// The unit a named column states (Phase 429): `None` when the column is absent and when it
    /// states none, as `typeOf` is for a type.
    let unitOf (name: string) (knowledge: SchemaKnowledge) : UnitOfMeasure option =
        columns knowledge |> List.tryFind (fun c -> c.Name = name) |> Option.bind _.Unit

    /// The named column's knowledge, or a column of that name the walk knows nothing about.
    let private known (name: string) (knowledge: SchemaKnowledge) : ColumnKnowledge =
        columns knowledge
        |> List.tryFind (fun c -> c.Name = name)
        |> Option.defaultValue (ColumnKnowledge.named name None)

    /// The schema the unit check reads: every column as a field, an undecided type standing in as
    /// a string — the check reads units, never types.
    let private unitSchema (knowledge: SchemaKnowledge) : Schema =
        columns knowledge |> List.map (ColumnKnowledge.toFieldAs StringType)

    /// The unit a derive's column carries over the input (Phase 429): what the check derives, and
    /// none where it refuses — the walk carries no refusal verdict (D26), so a refused derive reads
    /// as a column that states no unit, and the evaluator is where the refusal is met.
    let private derivedUnit (input: SchemaKnowledge) (expr: ColExpr) : UnitOfMeasure option =
        match DataFrame.unitOf (unitSchema input) expr with
        | Ok u -> u
        | Error _ -> None

    /// The exactness a named column carries (Phase 557, D43): `None` when the column is absent.
    let exactnessOf (name: string) (knowledge: SchemaKnowledge) : Exactness option =
        columns knowledge
        |> List.tryFind (fun c -> c.Name = name)
        |> Option.map _.Exactness

    /// A named column's mark; a column the walk cannot see is read as pinned, because the mark is a
    /// claim about what a host-rounded value reached and an unseen column was reached by none.
    let private markOf (input: SchemaKnowledge) (name: string) : Exactness =
        exactnessOf name input |> Option.defaultValue Exactness.Pinned

    /// The joined mark of the columns `names`: host-rounded where any one is.
    let private marksOf (input: SchemaKnowledge) (names: string list) : Exactness =
        names
        |> List.map (markOf input)
        |> List.fold ColumnKnowledge.joinExactness Exactness.Pinned

    /// The unit an aggregate's column carries over `input` (Phase 429; Phase 617 reads a weighted
    /// aggregate's weight unit too), by the evaluator's rule.
    let private aggregateUnitIn (input: SchemaKnowledge) (agg: Agg) : UnitOfMeasure option =
        DataFrame.aggregateUnit agg.Fn (unitOf agg.Of input) (agg.Weight |> Option.bind (fun w -> unitOf w input))

    /// The host-rounded operand an expression reads first, in evaluation order: a column so marked,
    /// or the name of a call the walk could not expand. `None` where it reads none. No scalar
    /// function is one since Phase 594 (D54): `Exp`, `Ln`, `Log10` and a float `Pow` are pinned.
    let rec private hostRoundedOperand (input: SchemaKnowledge) (e: ColExpr) : string option =
        let go = hostRoundedOperand input

        let first (xs: ColExpr list) = xs |> List.tryPick go

        match e with
        | Col name ->
            if markOf input name = Exactness.HostRounded then
                Some name
            else
                None
        | Lit _
        | Param _
        | Now _ -> None
        | ApplyFn(_, xs)
        | Coalesce xs -> first xs
        | Binary(_, a, b)
        | Quotient(a, b, _) -> first [ a; b ]
        | Not a
        | IsNull a
        | InParam(a, _)
        | Cast(_, a)
        | Rounded(a, _)
        | Convert(a, _)
        | Interpolate(a, _, _, _)
        | InterpolateParam(a, _, _, _)
        | InterpolateBound(a, _, _, _, _) -> go a
        | Case(cases, els) -> first ((cases |> List.collect (fun (w, t) -> [ w; t ])) @ [ els ])
        | InList(a, items) -> first (a :: items)
        // Phase 596: the walk reads the EXPANDED pipeline (`ofPipelineFrom`), so a call is its body
        // by here; one it cannot expand is marked, never read as pinned.
        | Call(name, _) -> Some name
        | Arg _ -> None

    /// The mark a derive's column carries (Phase 557, D43; D54): host-rounded exactly where the
    /// expression reads a column already so marked.
    let internal exprExactness (input: SchemaKnowledge) (expr: ColExpr) : Exactness =
        match hostRoundedOperand input expr with
        | Some _ -> Exactness.HostRounded
        | None -> Exactness.Pinned

    // ---- building it ----

    let private withColumns (cols: ColumnKnowledge list) (knowledge: SchemaKnowledge) : SchemaKnowledge =
        match knowledge with
        | SchemaKnowledge.Closed _ -> SchemaKnowledge.Closed cols
        | SchemaKnowledge.AtLeast(_, r) -> SchemaKnowledge.AtLeast(cols, r)

    /// Add a column, or RETYPE it in place where the name is already known — exactly what the
    /// evaluator's `Derive` does, position included.
    let private upsert (column: ColumnKnowledge) (knowledge: SchemaKnowledge) : SchemaKnowledge =
        let cols = columns knowledge

        if cols |> List.exists (fun c -> c.Name = column.Name) then
            knowledge
            |> withColumns (cols |> List.map (fun c -> if c.Name = column.Name then column else c))
        else
            knowledge |> withColumns (cols @ [ column ])

    /// Append a column unconditionally, duplicate name included — what the evaluator's `Window`
    /// does. Deliberately not `upsert`: a window whose `As` names an existing column is refused by
    /// the evaluator (Phase 450, D28), and a walk that retyped the column in place would describe
    /// an evaluation that answers `Ok`. Appending leaves the repeated name visible instead.
    let private appendColumn (column: ColumnKnowledge) (knowledge: SchemaKnowledge) : SchemaKnowledge =
        knowledge |> withColumns (columns knowledge @ [ column ])

    let private ofColumns (schema: Schema) : ColumnKnowledge list =
        schema |> List.map ColumnKnowledge.ofField

    /// A concrete schema is closed knowledge — the walk's starting point.
    let ofSchema (schema: Schema) : SchemaKnowledge =
        SchemaKnowledge.Closed(ofColumns schema)

    /// What is known about a `DataSource` before any transform runs. An `Embedded` table declares
    /// its own schema; a `Ref` is whatever `sources` declares, and an undeclared name degrades to
    /// "unknown" rather than to a guess or a refusal — refusing on the strength of a schema nobody
    /// declared would punish a caller for not answering a question it was never asked.
    let ofSource (sources: string -> Schema option) (source: DataSource) : SchemaKnowledge =
        match source with
        | Embedded table -> ofSchema table.Schema
        | Ref name ->
            match sources name with
            | Some schema -> ofSchema schema
            | None -> SchemaKnowledge.AtLeast([], "source '" + name + "' is a Ref with no declared schema")

    /// The type a window function's output column carries — pinned to the evaluator's own rule, not
    /// restated loosely: the positional/ranking family is `Int`, the accumulating family is `Float`
    /// (a running total over a decimal column a `Decimal`, Phase 277),
    /// and the shifting + running-extreme family keeps the source column's type, which is unknown
    /// exactly when the source column's type is.
    let private windowType (input: SchemaKnowledge) (spec: WindowSpec) : ColumnType option =
        match spec.Fn with
        | RowNumber
        | Rank
        | DenseRank
        | CompetitionRank
        | NTile _ -> Some IntType
        | RollingMean -> Some FloatType
        // Phase 277: a running total over a decimal column is a decimal (exact), over any other a
        // float — so it is known exactly when the source column's type is.
        | CumulSum
        | RollingSum ->
            match typeOf spec.Of input with
            | Some DecimalType -> Some DecimalType
            // Phase 895: exact over a 64-bit integer column, refused past the range.
            | Some Int64Type -> Some Int64Type
            | Some _ -> Some FloatType
            | None -> None
        | Lag
        | Lead
        | CumulMax
        | CumulMin -> typeOf spec.Of input

    /// The type an aggregate produces over a source column of `sourceType`. Where the source type is
    /// unknown, only the aggregates that IGNORE it can still be typed — which is a fact about the
    /// aggregate, not a fallback. `Column.aggType` stays the single source for the known case.
    let private aggregateType (fn: AggFn) (sourceType: ColumnType option) : ColumnType option =
        match sourceType with
        | Some ty -> Some(Column.aggType fn ty)
        | None ->
            match fn with
            | Count
            | CountDistinct -> Some IntType
            | Mean
            | Median
            | StdDev
            | WeightedSum
            | WeightedMean
            | WeightedVariance
            | EffectiveN -> Some FloatType
            | Sum
            | Min
            | Max
            | First
            | Last -> None

    /// One column of a union, from the left's knowledge and the right's, read through the evaluator's
    /// `unionField` (Phase 469, D36): its type where both sides' types are known and join, unknown
    /// where either is not — a join with an unknown type is no type the walk can name. A pair the
    /// evaluator refuses (two types no column holds, two units) reads as a column of unknown type:
    /// the walk carries no refusal verdict (D26), and the evaluator is where the refusal is met.
    let private unionColumn (left: ColumnKnowledge) (right: ColumnKnowledge) : ColumnKnowledge =
        // The output holds both sides' cells, so it is host-rounded where either side is (Phase 557).
        let mark = ColumnKnowledge.joinExactness left.Exactness right.Exactness

        match ColumnKnowledge.toField left, ColumnKnowledge.toField right with
        | Some l, Some r ->
            match DataFrame.unionField l r with
            | Ok f -> ColumnKnowledge.ofField f |> ColumnKnowledge.withExactness mark
            | Error _ ->
                { left with
                    Type = None
                    Exactness = mark }
        | _ ->
            // The unit is still decided: the unit rule reads units, never types, so both sides
            // stand in under one type for it, as the unit check's schema does.
            let untyped (c: ColumnKnowledge) =
                ColumnKnowledge.toFieldAs StringType { c with Type = None }

            match DataFrame.unionField (untyped left) (untyped right) with
            | Ok f ->
                { left with
                    Type = None
                    Unit = f.Unit
                    Exactness = mark }
            | Error _ ->
                { left with
                    Type = None
                    Exactness = mark }

    /// The output knowledge of ONE transform step over an input knowledge. Total, and evaluates
    /// nothing: every case is a rearrangement of names and declared types.
    let ofTransform (sources: string -> Schema option) (input: SchemaKnowledge) (step: Transform) : SchemaKnowledge =
        match step with
        // Row-set verbs: they drop, reorder or dedup ROWS and touch no column. The two set ops
        // take the LEFT schema through unchanged — the evaluator requires the two column-name lists
        // to agree before it gets here, so a disagreement is an `EvalError`, never a schema.
        | Filter _
        | Sort _
        | Distinct
        | Limit _
        | Intersect _
        | Except _
        // Phase 852: a downsampling keeps some of its input rows, whole (D852.1).
        | Lttb _
        | EnvelopeBin _
        // Phase 596: a definition changes no column (the walk reads the expanded pipeline).
        | Define _ -> input

        // A union keeps the left's names and joins each column's type with the right's, through the
        // evaluator's own `unionField` (Phase 469, D36). The right is read as a join reads it.
        | Union source ->
            match input, ofSource sources source with
            // An undeclared right: every name stays (an answer has the left's names), and every
            // type is unknown, because the right's type may widen it.
            | _, SchemaKnowledge.AtLeast _ ->
                input
                |> withColumns (columns input |> List.map (fun c -> { c with Type = None }))
            // Both closed: the evaluator zips the two schemas by position once their names agree,
            // and so does the walk. Names that disagree are the evaluator's refusal; the walk
            // carries no refusal verdict (D26) and answers the input.
            | SchemaKnowledge.Closed left, SchemaKnowledge.Closed right ->
                if List.map _.Name left = List.map _.Name right then
                    SchemaKnowledge.Closed(List.map2 unionColumn left right)
                else
                    input
            // An open left names columns, not positions: each visible column meets the right's
            // first column of its name, which is the one it is zipped with when the names agree.
            | SchemaKnowledge.AtLeast(cols, r), SchemaKnowledge.Closed right ->
                SchemaKnowledge.AtLeast(
                    cols
                    |> List.map (fun c ->
                        match right |> List.tryFind (fun rc -> rc.Name = c.Name) with
                        | Some rc -> unionColumn c rc
                        | None -> c),
                    r
                )

        // Project CLOSES the set however open the input was: the output is exactly the listed
        // columns, under their output names, in the listed order, whatever else the input carried.
        | Project pairs ->
            SchemaKnowledge.Closed(
                pairs
                |> List.map (fun (source, out) -> known source input |> ColumnKnowledge.renamed out)
            )

        // The name is declared; the type is the one the evaluator gives the column (Phase 338): the
        // typer's decided type on every frame, `StringType` for an expression with no present
        // value, and unknown exactly where the cells decide it — a `Param`, a `Now`, a column the
        // walk cannot type, a join of two types the exact typer keeps apart — or the derive is
        // refused. The typer reads the columns whose types are known; one the walk cannot type
        // reads as absent, which types the expression as undecidable rather than as anything false.
        | Derive(name, expr) ->
            let typed = columns input |> List.choose ColumnKnowledge.toField

            upsert
                (ColumnKnowledge.named name (DataFrame.derivedColumnType typed expr)
                 |> ColumnKnowledge.withUnit (derivedUnit input expr)
                 |> ColumnKnowledge.withExactness (exprExactness input expr))
                input

        // GroupBy closes the set too: the key columns then one column per aggregate, and nothing
        // survives that was not named. An aggregate over a host-rounded column is host-rounded,
        // `Count` excepted — presence is decided by the table before any host is called (Phase 557);
        // a `CountDistinct` is a decision over the values, so it keeps the mark.
        | GroupBy(keys, aggs) ->
            SchemaKnowledge.Closed(
                (keys |> List.map (fun key -> known key input))
                @ (aggs
                   |> List.map (fun agg ->
                       ColumnKnowledge.named agg.Name (aggregateType agg.Fn (typeOf agg.Of input))
                       |> ColumnKnowledge.withUnit (aggregateUnitIn input agg)
                       |> ColumnKnowledge.withExactness (
                           match agg.Fn with
                           | Count -> Exactness.Pinned
                           // A weighted aggregate reads its weight's values too (Phase 617).
                           | _ -> marksOf input (Agg.reads agg)
                       )))
            )

        // Phase 592 (D53) — a fit's tables are closed: the keys and a fixed set of statistics, or the
        // input with one appended column. Every statistic is a pinned operation over the rows, so a
        // column is host-rounded only where the response, a key, the weights or a term already is.
        | Fit spec ->
            let mark =
                (spec.Response :: spec.GroupBy @ Option.toList spec.Weights)
                |> List.map (markOf input)
                |> List.append (FitSpec.exprs spec |> List.map (exprExactness input))
                |> List.fold ColumnKnowledge.joinExactness Exactness.Pinned

            let yType = typeOf spec.Response input
            let yUnit = unitOf spec.Response input
            let units = DataFrame.fitStatUnits spec yUnit

            // The type a column stated against the response takes: decimal for a decimal response,
            // float for an int or a float one, unknown where the response's type is.
            let againstY =
                yType
                |> Option.map (fun ty -> if ty = DecimalType then DecimalType else FloatType)

            // A deviance is decimal only where the link keeps it a sum of decimal squares (Phase 595).
            let devianceType = if units.DecimalDeviance then againstY else Some FloatType

            let col (name: string) (ty: ColumnType option) (unit: UnitOfMeasure option) =
                ColumnKnowledge.named name ty
                |> ColumnKnowledge.withUnit unit
                |> ColumnKnowledge.withExactness mark

            let keys = spec.GroupBy |> List.map (fun key -> known key input)

            match spec.Output with
            | FitOutput.Coefficients ->
                SchemaKnowledge.Closed(
                    keys
                    @ [ col "term" (Some StringType) None
                        col "estimate" (Some FloatType) None
                        col "std_error" (Some FloatType) None
                        col "t" (Some FloatType) None
                        col "unit" (Some StringType) None ]
                )
            | FitOutput.Summary ->
                SchemaKnowledge.Closed(
                    keys
                    @ [ col "n" (Some IntType) None
                        col "df" (Some IntType) None
                        col "sigma" (Some FloatType) units.Sigma
                        col "r2" (Some FloatType) None
                        col "rank" (Some IntType) None
                        col "deviance" devianceType units.Deviance
                        col "null_deviance" devianceType units.Deviance
                        col "dispersion" (Some FloatType) units.Dispersion
                        col "iterations" (Some IntType) None
                        col "converged" (Some BoolType) None ]
                    // Phase 600 (D58 item 8): θ in the response's unit, under the negative binomial.
                    @ (if DataFrame.fitStatesTheta spec then
                           [ col "theta" (Some FloatType) yUnit
                             col "theta_std_error" (Some FloatType) yUnit
                             col "alternations" (Some IntType) None ]
                       else
                           [])
                )
            | FitOutput.Fitted
            | FitOutput.Residuals ->
                let name = DataFrame.fitAppendedColumn spec.Output |> Option.get
                input |> appendColumn (col name againstY yUnit)

        // Phase 597 (D56) — a prediction appends closed float columns to its input: `predicted`, and from
        // training rows `se_fit`, `se_pred` and an interval's bounds. Every value is a pinned operation
        // (the t quantile is `Distributions`', `exp` is `Elementary`'s), so a column is host-rounded
        // only where a term, a key or the training rows it reads already are.
        | Predict spec ->
            let fit = spec.Fit

            let inputMark =
                (fit.GroupBy |> List.map (markOf input))
                @ (FitSpec.exprs fit |> List.map (exprExactness input))

            let col (mark: Exactness) (name: string) (unit: UnitOfMeasure option) =
                ColumnKnowledge.named name (Some FloatType)
                |> ColumnKnowledge.withUnit unit
                |> ColumnKnowledge.withExactness mark

            match spec.Model with
            | PredictModel.Coefficients source ->
                let table = ofSource sources source

                let mark =
                    (markOf table "estimate" :: inputMark)
                    |> List.fold ColumnKnowledge.joinExactness Exactness.Pinned

                input |> appendColumn (col mark "predicted" None)
            | PredictModel.Training source ->
                let training = ofSource sources source

                let mark =
                    ((fit.Response :: fit.GroupBy @ Option.toList fit.Weights)
                     |> List.map (markOf training))
                    @ (FitSpec.exprs fit |> List.map (exprExactness training))
                    @ inputMark
                    |> List.fold ColumnKnowledge.joinExactness Exactness.Pinned

                let units = DataFrame.predictUnits spec (unitOf fit.Response training)

                DataFrame.predictColumns spec
                |> List.fold (fun k name -> appendColumn (col mark name (units.Of name)) k) input

        // Phase 621 (D76) — a clustering's tables are closed: the input with `cluster` appended, or the
        // keys and a fixed set of columns. Every value is a pinned operation over the features (the
        // draws are `Rng`'s), so a column is host-rounded only where a key or a feature already is.
        | KMeans spec ->
            let mark =
                (spec.GroupBy |> List.map (markOf input))
                @ (KMeansSpec.exprs spec |> List.map (exprExactness input))
                |> List.fold ColumnKnowledge.joinExactness Exactness.Pinned

            let col (name: string, ty: ColumnType) =
                ColumnKnowledge.named name (Some ty) |> ColumnKnowledge.withExactness mark

            match spec.Output with
            | KMeansOutput.Assignments -> input |> appendColumn (col (DataFrame.kmeansClusterColumn, IntType))
            | KMeansOutput.Centres ->
                // A centre is in its feature's unit unless the features were scaled.
                let units =
                    if spec.Standardise then
                        Map.empty
                    else
                        spec.Features
                        |> List.map (fun (name, e) -> name, derivedUnit input e)
                        |> Map.ofList

                SchemaKnowledge.Closed(
                    (spec.GroupBy |> List.map (fun key -> known key input))
                    @ (DataFrame.kmeansColumns spec
                       |> List.map (fun (name, ty) ->
                           col (name, ty)
                           |> ColumnKnowledge.withUnit (units |> Map.tryFind name |> Option.flatten)))
                )
            | KMeansOutput.Summary ->
                SchemaKnowledge.Closed(
                    (spec.GroupBy |> List.map (fun key -> known key input))
                    @ (DataFrame.kmeansColumns spec |> List.map col)
                )

        // Phase 621 (D76) — a resampling's tables are closed: the keys, the replicate and one column
        // per aggregate typed as a `GroupBy` types it, or the keys and the summary's fixed columns. A
        // column is host-rounded only where a key, the cluster column or an aggregate's source is.
        | Bootstrap spec ->
            let mark =
                (spec.GroupBy
                 @ Option.toList spec.Cluster
                 @ (spec.Aggregates |> List.collect Agg.reads))
                |> marksOf input

            let col (name: string, ty: ColumnType option) =
                ColumnKnowledge.named name ty |> ColumnKnowledge.withExactness mark

            let keys = spec.GroupBy |> List.map (fun key -> known key input)

            match spec.Output with
            | BootstrapOutput.Replicates ->
                SchemaKnowledge.Closed(
                    keys
                    @ (col ("replicate", Some IntType)
                       :: (spec.Aggregates
                           |> List.map (fun agg ->
                               col (agg.Name, aggregateType agg.Fn (typeOf agg.Of input))
                               |> ColumnKnowledge.withUnit (aggregateUnitIn input agg))))
                )
            | BootstrapOutput.Summary ->
                SchemaKnowledge.Closed(
                    keys
                    @ (DataFrame.bootstrapSummaryColumns spec
                       |> List.map (fun (name, ty) -> col (name, Some ty)))
                )

        // A window column's lineage is its source column and its keys (Phase 557): a value window
        // reads the source, and every window's partition and order are decided over the keys.
        | Window spec ->
            let keys = spec.PartitionBy @ (spec.OrderBy |> List.map fst)

            let mark =
                let overKeys =
                    keys
                    |> List.fold (fun m k -> ColumnKnowledge.joinExactness m (markOf input k)) Exactness.Pinned

                match spec.Fn with
                | RowNumber
                | Rank
                | DenseRank
                | CompetitionRank
                | NTile _ -> overKeys
                | _ -> ColumnKnowledge.joinExactness overKeys (markOf input spec.Of)

            input
            |> appendColumn (
                ColumnKnowledge.named spec.As (windowType input spec)
                |> ColumnKnowledge.withUnit (DataFrame.windowUnit spec.Fn (unitOf spec.Of input))
                |> ColumnKnowledge.withExactness mark
            )

        // The index columns are known; the value columns are one per DISTINCT PRESENT VALUE in the
        // `on` column, which is data. Not even their number is derivable, so the set opens here and
        // every later step inherits that.
        | Pivot spec ->
            SchemaKnowledge.AtLeast(
                spec.Index |> List.map (fun name -> known name input),
                "a pivot's value columns are named by the data — one per distinct value in its `on` column"
            )

        | Unpivot(idVars, valueVars) ->
            // The evaluator's rule over the value columns' declared types (Phase 338): decided where
            // every value column's type is known and they join, unknown where one is not known or
            // only the cells decide. The value column's unit is the one every value column states
            // (Phase 429), read off the same knowledge.
            let valueType =
                let types = valueVars |> List.map (fun name -> typeOf name input)

                if types |> List.forall Option.isSome then
                    match DataFrame.unpivotTyping (types |> List.choose id) with
                    | DataFrame.Decided ty -> Some ty
                    | DataFrame.ByCells
                    | DataFrame.Refused -> None
                else
                    None

            // The value column holds every value column's cells, so it is host-rounded where any
            // of them is (Phase 557).
            let valueMark =
                valueVars
                |> List.fold (fun m v -> ColumnKnowledge.joinExactness m (markOf input v)) Exactness.Pinned

            SchemaKnowledge.Closed(
                (idVars |> List.map (fun name -> known name input))
                @ [ ColumnKnowledge.named "variable" (Some StringType)
                    ColumnKnowledge.named "value" valueType
                    |> ColumnKnowledge.withUnit (DataFrame.unpivotUnit (unitSchema input) valueVars)
                    |> ColumnKnowledge.withExactness valueMark ]
            )

        | Join(source, _, how) ->
            match how with
            // The FILTERING joins (Phase 101) keep the LEFT schema only — each qualifying left row
            // once, no right columns — so neither the right source's schema nor the collision-suffix
            // rule below is reached, and an unknown right source costs the walk nothing.
            | Semi
            | Anti -> input

            | Inner
            | Left
            | Right
            | Outer ->
                match input with
                // The evaluator suffixes a right column whose name collides with a LEFT one
                // (`DataFrame.joinRightNames`, unique against the whole output). So a right column's
                // OUTPUT name is a function of the left's names — and while any left name is
                // invisible, every right column's name is undecidable between `x`, `x_right` and
                // `x_right_2`. That is why an open left contributes no right columns at all rather
                // than guessing that no collision occurred.
                | SchemaKnowledge.AtLeast(cols, r) ->
                    SchemaKnowledge.AtLeast(
                        cols,
                        r
                        + " — and a join's right-hand output names depend on the left's, so they cannot be named either"
                    )
                | SchemaKnowledge.Closed left ->
                    let right = ofSource sources source
                    let rightCols = columns right

                    let renamed =
                        DataFrame.joinRightNames (left |> List.map _.Name) (rightCols |> List.map _.Name)
                        |> List.map2 (fun c name -> ColumnKnowledge.renamed name c) rightCols

                    match right with
                    | SchemaKnowledge.Closed _ -> SchemaKnowledge.Closed(left @ renamed)
                    // An OPEN right: a colliding right column's suffix is the first one free against
                    // every right name too, and the right's unnamed columns may hold `x_right` — so
                    // only the right columns that keep their own names can be named.
                    | SchemaKnowledge.AtLeast(_, r) ->
                        let leftNames = left |> List.map _.Name |> Set.ofList
                        let kept = rightCols |> List.filter (fun c -> not (Set.contains c.Name leftNames))

                        if kept.Length = rightCols.Length then
                            SchemaKnowledge.AtLeast(left @ kept, r)
                        else
                            SchemaKnowledge.AtLeast(
                                left @ kept,
                                r
                                + " — and a right column colliding with a left name takes a suffix the right's unnamed columns decide, so it cannot be named either"
                            )

    /// The pipeline a static reader walks (Phase 596): expanded where its functions register, as
    /// written where they are refused (the evaluation answers that refusal).
    let private expandedOrWritten (pipeline: Transform list) : Transform list =
        match FnDef.expand pipeline with
        | Ok expanded -> expanded
        | Error _ -> pipeline

    /// Fold a pipeline over knowledge already in hand — the general form, and the one a consumer
    /// that interleaves its own per-step checks with the walk reaches for.
    let ofPipelineFrom
        (sources: string -> Schema option)
        (input: SchemaKnowledge)
        (pipeline: Transform list)
        : SchemaKnowledge =
        // Phase 596: the walk reads the EXPANDED pipeline, so a call's column is typed, unitised and
        // marked exactly as its body's; one whose functions are refused is walked as written.
        expandedOrWritten pipeline |> List.fold (ofTransform sources) input

    /// The output knowledge of a whole pipeline over a concrete input schema. Total. A `Ref` source
    /// inside a `Join` / set op is undeclared here (the result opens, with the reason naming the
    /// unresolved name); a caller that CAN declare them uses `ofPipelineFrom` with `ofMap`.
    let ofPipeline (schema: Schema) (pipeline: Transform list) : SchemaKnowledge =
        ofPipelineFrom noSources (ofSchema schema) pipeline

    /// The input columns a step REQUIRES (Phase 739, `D739.1`): exactly the names whose absence from
    /// its input the evaluator refuses as `EvalError.UnknownColumn`, distinct, in the order the step
    /// names them. `ofTransform` says what a step answers; this says what it reads, so a consumer that
    /// checks a pipeline before running it holds each step's reads against the knowledge before that
    /// step and keeps no per-verb copy of either.
    ///
    /// - A column of an EXPRESSION (a filter's predicate, a derive's, a fit's or a prediction's terms
    ///   and offset, a clustering's features) is required although the evaluator refuses it only where
    ///   an evaluation reaches it (`ResolvedExpr`): over no rows, in an untaken `Case` branch or behind
    ///   a `Coalesce` that stopped early it is not read. Which branch is reached is the data's, and a
    ///   static reader holds none.
    /// - A `Sort` key and a `Window` partition and order key are refused by name (`unknownKey`, D21 and
    ///   D26), and are required; a key held in a `Slot.Param` is named only once it is bound
    ///   (`Transform.substitute`), so the step as written requires nothing of it. A ranking window
    ///   function (`RowNumber`, the three ranks, `NTile`) never reads its `Of`.
    /// - A step's other table (a join's right source, a set operation's peer, a prediction's model) is
    ///   not its input: what the step requires of it is `peerReadsOf`'s. A set operation requires its
    ///   input's column NAMES to equal its peer's, which is a refusal of its own (`JoinError`, answered
    ///   by `namesMustMatch`) and not a read.
    ///
    /// Total over the closed `Transform` with no catch-all, so a verb this package admits is answered here
    /// or the package does not compile.
    let readsOf (step: Transform) : string list =
        let exprs = List.collect DataFrame.Planner.exprCols

        let reads =
            match step with
            | Filter p -> exprs [ p ]
            | Derive(_, e) -> exprs [ e ]
            | Project pairs -> pairs |> List.map fst
            | GroupBy(keys, aggs) -> keys @ (aggs |> List.collect Agg.reads)
            | Join(_, on, _) -> on |> List.map fst
            | Window spec ->
                (if DataFrame.windowReadsOf spec.Fn then [ spec.Of ] else [])
                @ spec.PartitionBy
                @ (spec.OrderBy |> List.map fst)
            | Pivot spec -> spec.Index @ [ spec.On; spec.Values ]
            | Unpivot(idVars, valueVars) -> idVars @ valueVars
            | Sort by -> by |> List.choose (fst >> Slot.tryLit)
            | Fit spec ->
                (spec.Response :: spec.GroupBy)
                @ Option.toList spec.Weights
                @ exprs (FitSpec.exprs spec)
            | Predict spec -> spec.Fit.GroupBy @ exprs (FitSpec.exprs spec.Fit)
            | KMeans spec -> spec.GroupBy @ exprs (KMeansSpec.exprs spec)
            | Bootstrap spec ->
                spec.GroupBy
                @ Option.toList spec.Cluster
                @ (spec.Aggregates |> List.collect Agg.reads)
            | Lttb spec -> spec.X :: spec.Y :: Option.toList spec.Withheld
            | EnvelopeBin spec -> spec.X :: spec.Y :: Option.toList spec.Withheld
            | Distinct
            | Limit _
            | Union _
            | Intersect _
            | Except _
            | Define _ -> []

        List.distinct reads

    /// What a step requires of each table it reads besides its input (Phase 743, `D743.1`), one entry
    /// per source `Transform.sourcesOf` names, in its order: the names whose absence from THAT table the
    /// evaluator refuses as `EvalError.UnknownColumn`, distinct, in the order the step names them.
    /// `readsOf`'s twin for the other tables, so a consumer holds each list against
    /// `ofSource` of its source exactly as it holds `readsOf` against the step's input.
    ///
    /// - A `Join` requires the RIGHT key of every pair, for every kind (`joinKeyIdx` resolves both
    ///   sides before a kind is read).
    /// - A `Predict` from its training rows requires of them what a `Fit` of its spec requires of its
    ///   input (the training design is the fit's: the response, the group keys, the weights, every
    ///   column a term or the offset names); from a coefficient table, the spec's group keys, `term`
    ///   and `estimate` (its other columns are not read).
    /// - A set operation requires no column of its peer by name: it refuses a peer whose names differ
    ///   from its input's as a `JoinError` (`namesMustMatch`), so its entry lists nothing.
    ///
    /// Total over the closed `Transform` with no catch-all.
    let peerReadsOf (step: Transform) : (DataSource * string list) list =
        match step with
        | Join(source, on, _) -> [ source, on |> List.map snd |> List.distinct ]
        | Union source
        | Intersect source
        | Except source -> [ source, [] ]
        | Predict spec ->
            match spec.Model with
            | PredictModel.Training source -> [ source, readsOf (Fit spec.Fit) ]
            | PredictModel.Coefficients source -> [ source, List.distinct (spec.Fit.GroupBy @ [ "term"; "estimate" ]) ]
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Define _
        | Fit _
        | KMeans _
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _ -> []

    /// The table whose column NAMES, in order, the step's input must carry exactly (Phase 743,
    /// `D743.1`): the peer of a `Union`, an `Intersect` or an `Except`, each of which the evaluator
    /// refuses as a `JoinError` when the two name lists differ, before it reads a row; `None` for every
    /// other step. Total over the closed `Transform` with no catch-all.
    let namesMustMatch (step: Transform) : DataSource option =
        match step with
        | Union source
        | Intersect source
        | Except source -> Some source
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Join _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Define _
        | Fit _
        | Predict _
        | KMeans _
        | Bootstrap _
        | Lttb _
        | EnvelopeBin _ -> None

    // ---- Phase 557 (D43 choice (c)): the discrete decisions a host-rounded value reaches ----

    /// The decisions inside ONE expression at step `i`: a `Round` / `Floor` / `Ceil` / `Rounded`
    /// over a host-rounded operand, and a `Cast` of one to an int or a decimal — each a value two
    /// hosts a last ulp apart can round to different results.
    let rec private decisionsIn (i: int) (input: SchemaKnowledge) (e: ColExpr) : HostRoundedDecision list =
        let go = decisionsIn i input
        let many (xs: ColExpr list) = xs |> List.collect go

        let over (verb: string) (a: ColExpr) =
            match hostRoundedOperand input a with
            | Some operand ->
                [ { Step = i
                    Verb = verb
                    Operand = operand } ]
            | None -> []

        match e with
        | Col _
        | Lit _
        | Param _
        | Now _ -> []
        | ApplyFn(Round, [ a ]) -> over "round" a @ go a
        | ApplyFn(Floor, [ a ]) -> over "floor" a @ go a
        | ApplyFn(Ceil, [ a ]) -> over "ceil" a @ go a
        | Rounded(a, _) -> over "rounded" a @ go a
        | Cast(IntType, a) -> over "cast int" a @ go a
        | Cast(DecimalType, a) -> over "cast decimal" a @ go a
        | ApplyFn(_, xs)
        | Coalesce xs -> many xs
        | Binary(_, a, b)
        | Quotient(a, b, _) -> many [ a; b ]
        | Not a
        | IsNull a
        | InParam(a, _)
        | Cast(_, a)
        | Convert(a, _) -> go a
        // Phase 596: a curve that jumps — a step, or a null outside its knots — decides which side of
        // a knot its operand fell; a continuous one (linear or monotone cubic, clamped) decides nothing.
        | Interpolate(a, _, kind, outside)
        | InterpolateParam(a, _, kind, outside)
        | InterpolateBound(a, _, _, kind, outside) ->
            match kind, outside with
            | InterpKind.Step, _
            | _, InterpOutside.Null -> over "interpolate" a @ go a
            | _ -> go a
        | Call(_, xs) -> many xs
        | Arg _ -> []
        | Case(cases, els) -> many ((cases |> List.collect (fun (w, t) -> [ w; t ])) @ [ els ])
        | InList(a, items) -> many (a :: items)

    /// The decisions ONE step makes over its input's marks.
    let private decisionsOf (i: int) (input: SchemaKnowledge) (step: Transform) : HostRoundedDecision list =
        let keyed (verb: string) (names: string list) =
            names
            |> List.filter (fun n -> markOf input n = Exactness.HostRounded)
            |> List.map (fun n -> { Step = i; Verb = verb; Operand = n })

        match step with
        | Filter pred ->
            (match hostRoundedOperand input pred with
             | Some operand ->
                 [ { Step = i
                     Verb = "filter"
                     Operand = operand } ]
             | None -> [])
            @ decisionsIn i input pred
        | Derive(_, e) -> decisionsIn i input e
        | Sort keys ->
            keys
            |> List.choose (fun (key, _) ->
                match key with
                | Slot.Lit name -> Some name
                | Slot.Param _ -> None)
            |> keyed "sort key"
        | GroupBy(keys, aggs) ->
            keyed "group-by key" keys
            @ (aggs
               |> List.filter (fun agg -> agg.Fn = CountDistinct)
               |> List.map _.Of
               |> keyed "count-distinct")
        | Join(_, on, _) -> keyed "join key" (on |> List.map fst)
        | Distinct -> keyed "distinct" (names input)
        | Intersect _ -> keyed "intersect" (names input)
        | Except _ -> keyed "except" (names input)
        | Pivot spec -> keyed "pivot key" (spec.Index @ [ spec.On ])
        | Window spec -> keyed "window key" (spec.PartitionBy @ (spec.OrderBy |> List.map fst))
        // Phase 592: a fit groups on its keys, codes a categorical term by its levels, and decides each
        // column's rank (D49 item 11) over the values its terms compute.
        | Fit spec ->
            keyed "fit key" spec.GroupBy
            @ (FitSpec.exprs spec
               |> List.collect (fun e ->
                   (match hostRoundedOperand input e with
                    | Some operand ->
                        [ { Step = i
                            Verb = "fit rank"
                            Operand = operand } ]
                    | None -> [])
                   @ decisionsIn i input e))
        // Phase 597: a prediction finds each row's group by its keys and codes a categorical term by the
        // fit's levels, over the values its terms compute on the step's input.
        | Predict spec ->
            keyed "predict key" spec.Fit.GroupBy
            @ (FitSpec.exprs spec.Fit
               |> List.collect (fun e ->
                   (match hostRoundedOperand input e with
                    | Some operand ->
                        [ { Step = i
                            Verb = "predict level"
                            Operand = operand } ]
                    | None -> [])
                   @ decisionsIn i input e))
        // Phase 621: a clustering groups on its keys and assigns each row to its nearest centre over the
        // values its features compute; a resampling groups on its keys and its cluster column.
        | KMeans spec ->
            keyed "kmeans key" spec.GroupBy
            @ (KMeansSpec.exprs spec
               |> List.collect (fun e ->
                   (match hostRoundedOperand input e with
                    | Some operand ->
                        [ { Step = i
                            Verb = "kmeans assignment"
                            Operand = operand } ]
                    | None -> [])
                   @ decisionsIn i input e))
        | Bootstrap spec ->
            keyed "bootstrap key" (spec.GroupBy @ Option.toList spec.Cluster)
            @ (spec.Aggregates
               |> List.filter (fun agg -> agg.Fn = CountDistinct)
               |> List.map _.Of
               |> keyed "count-distinct")
        // Phase 852: a downsampling compares its points' areas or values, over the ordering and the
        // value columns.
        | Lttb spec -> keyed "lttb point" [ spec.X; spec.Y ]
        | EnvelopeBin spec -> keyed "envelope point" [ spec.X; spec.Y ]
        | Project _
        | Limit _
        | Union _
        | Unpivot _
        | Define _ -> []

    /// Every discrete decision a host-rounded value reaches in `pipeline` over knowledge already in
    /// hand (Phase 557, D43 choice (c)), in pipeline order: a `Filter` whose predicate reads one; a
    /// `Sort`, `GroupBy`, `Join`, `Distinct`, `Intersect`, `Except`, `Pivot` or `Window` keyed on one;
    /// a `CountDistinct` over one; and, inside any expression, a `Round` / `Floor` / `Ceil` /
    /// `Rounded` over one or a `Cast` of one to an int or a decimal. Each is admitted — the pipeline
    /// evaluates — and reported, because two hosts a last ulp apart can decide it differently, so
    /// the cross-host law promises its tolerance only on a column no such decision reaches. A
    /// pipeline reading no host-rounded value reports none, which is every pipeline over pinned input
    /// knowledge since Phase 594 (D54).
    let hostRoundedDecisionsFrom
        (sources: string -> Schema option)
        (input: SchemaKnowledge)
        (pipeline: Transform list)
        : HostRoundedDecision list =
        // Phase 596: the decisions are read off the expanded pipeline; each `Step` is then the
        // index of the WRITTEN step it came from (expansion drops only `Define` steps).
        let walked = expandedOrWritten pipeline

        let written =
            if List.length walked = List.length pipeline then
                [| 0 .. List.length pipeline - 1 |]
            else
                pipeline
                |> List.indexed
                |> List.choose (fun (i, t) ->
                    match t with
                    | Define _ -> None
                    | _ -> Some i)
                |> Array.ofList

        let _, _, decisions =
            walked
            |> List.fold
                (fun (i, knowledge, acc) step ->
                    i + 1, ofTransform sources knowledge step, acc @ decisionsOf written[i] knowledge step)
                (0, input, [])

        decisions

    /// `hostRoundedDecisionsFrom` over a concrete input schema with no declared sources.
    let hostRoundedDecisions (schema: Schema) (pipeline: Transform list) : HostRoundedDecision list =
        hostRoundedDecisionsFrom noSources (ofSchema schema) pipeline
