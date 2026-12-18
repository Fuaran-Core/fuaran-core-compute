namespace Fuaran.Compute

open Fuaran.Core

// The vocabulary of the algebra: the closed types a pipeline is written in (`ColExpr`, `Transform` and every type
// they carry, the spec records of the model steps, the plan report) and the total derivations over them (`module
// ColExpr`, `module Transform`). Moved out of `DataFrame.fs` unchanged by Phase 736 (`D736.1`); the first of the
// algebra's files in the compile order, because everything after it is written over these types and they read
// only `Fuaran.Core`.

// `AggFn` (the group/window aggregate function set) moved to `Fuaran.Core.Column` (Phase 36) so the
// aggregate semantics are a public, single-source surface (`Column.aggregate`) the `GroupBy`/`Pivot`
// evaluation below *calls* rather than inlines. It stays `Fuaran.Core.AggFn`, reached here through
// `open Fuaran.Core` since this layer took its own namespace (Phase 322), so every reference is unchanged.

type JoinKind =
    | Inner
    | Left
    | Right
    | Outer
    /// Phase 101 — keep each LEFT row that has at least one match on the right, ONCE, with the left
    /// schema only (no right columns, no fan-out). Not expressible as `Left` + a filter: a left row
    /// matching two right rows is duplicated by `Left`, and a `Distinct` afterwards cannot undo that
    /// without also collapsing rows the input legitimately duplicated.
    | Semi
    /// Phase 101 — the complement of `Semi`: keep each LEFT row with NO match on the right, with the
    /// left schema only. This one IS expressible as `Left` + `IsNull(<right key>)` + `Project`
    /// (`cellEq` never matches a null, so a matched row's right key is always present, and an
    /// unmatched left row yields exactly one output row) — the case is here for closed-set symmetry
    /// with `Semi` and because the idiom is three steps and a schema leak, not one verb.
    | Anti

type WindowFn =
    | RowNumber
    /// **Deprecated (Phase 414, `DECISIONS.md` D24): write `DenseRank` or `CompetitionRank`.**
    /// `DenseRank` is this exact computation; `CompetitionRank` is SQL's `RANK()`, which this is
    /// NOT. Ties share a rank and the NEXT distinct order key is the next integer — the gapless
    /// "dense" rank (`1, 1, 2`), where SQL's `RANK()` gaps (`1, 1, 3`). The name predates the
    /// distinction.
    ///
    /// Deprecated in documentation only, never by `[<Obsolete>]`: an obsolete union case warns at
    /// every exhaustive match over `WindowFn`, which a consumer building with warnings as errors
    /// could not silence without a wildcard. It evaluates, encodes (`"rank"`) and decodes exactly
    /// as it always has, so no existing pipeline's output or wire form changes. It is never
    /// re-pointed at the gapped semantics; it may be REMOVED no earlier than `1.0.0`, with the wire
    /// tag `"rank"` kept as a decode alias of `DenseRank` (D24).
    | Rank
    | Lag
    | Lead
    | CumulSum
    | RollingMean
    /// Phase 101 — the explicit spelling of gapless ranking: ties share a rank, the next distinct
    /// order key is `rank + 1`. Byte-identical to `Rank`; a reader reaching for either gets the
    /// semantics its name promises.
    | DenseRank
    /// Phase 101 — SQL `RANK()`: ties share the LOWEST rank of the tied block and the next distinct
    /// order key skips by the block's size (`1, 1, 3`). The member of the ranking family that had no
    /// spelling at all: `Rank` already computed the dense variant.
    | CompetitionRank
    /// Phase 101 — SQL `NTILE(n)`: distribute the partition's ordered rows into `n` buckets as evenly
    /// as possible, the first `rowCount % n` buckets taking one extra row. `n < 1` is a named
    /// `EvalError`, never a division. The bucket count rides an additive `"n"` wire field present only
    /// for this case, so every other window step's wire is byte-unchanged.
    | NTile of buckets: int
    /// Phase 101 — the running maximum over present values (nulls carry the prior value forward; a
    /// leading run of nulls is `Null`). Keeps the source column's type, exactly as `AggFn.Max` does.
    | CumulMax
    /// Phase 101 — the running minimum; `CumulMax`'s pair.
    | CumulMin
    /// Phase 101 — the trailing-window total over the SAME pinned window `RollingMean` averages
    /// (current + 2 preceding, present values only; `Null` when the window holds none). `Float`, like
    /// `RollingMean`, so the two compose without a cast.
    | RollingSum

type SortDir =
    | Asc
    | Desc

// ---------------------------------------------------------------------------
//  Deliberate omissions from the scalar/verb vocabulary (Phase 101) — decisions,
//  not gaps. Recorded here because this is where a reader adding a function looks;
//  the full reasoning is D13 of the Fuaran.Core repository's DECISIONS.md, taken
//  before this strand was cut from it (this repository's own D13 is another entry).
//
//  * NO CLOCK — no `Now` / `Today` / `CurrentDate`. The evaluator is a pure function of
//    (table, env, pipeline): a clock would make the same pipeline over the same data
//    produce different answers on two hosts (and on one host twice), which is precisely
//    what `Conformance.transformLaws` byte-identity and deterministic replay certify
//    against. The intended route is a host-injected `Param` — bind `"today"` once at the
//    edge and the pipeline stays a total function. `DateDiffDays` then does the arithmetic.
//  * NO REGEX — no `Matches` / `RegexReplace` / `RegexExtract`. Regex has no portable
//    semantics: .NET, JS, Go and Rust differ on syntax, escapes, Unicode classes and
//    (for the backtracking engines) worst-case time, so a pattern is not a cross-host
//    value. Reach for `Contains` / `StartsWith` / `EndsWith` / `IndexOf` / `Substr` /
//    `Replace`, or derive the column host-side before it enters the algebra.
//  * `Pow` / `Exp` / `Ln` / `Log10` ARE present (Phase 557, D43) and EXACT on every host
//    (Phase 594, D54): an INTEGER-exponent `Pow` runs one pinned routine (binary
//    exponentiation over IEEE-754 multiplication, one reciprocal for a negative exponent);
//    a non-integer `Pow`, `Exp`, `Ln` and `Log10` read the special-value table first and
//    then the pinned routines of `Fuaran.Compute.Elementary` (D52), never the
//    host's maths library, so every one is byte-identical across hosts. `Sqrt` is pinned
//    by IEEE-754 itself (correctly rounded). The static walk's `HostRounded` mark
//    (`Exactness`) is no longer reached by any scalar function here; it stays for a value
//    whose lineage the caller declares host-rounded.
//  * NO `Split` and NO explode/flatten — the columnar `Cell` is a closed FLAT scalar set,
//    and a list-valued cell was explicitly rejected (D12) for blast radius and model
//    coherence. Both verbs need a value shape the model does not have, so the gap is in
//    the type model rather than the verb set; a host flattens before handing Core a table.
//  * NO `PadLeft` / number formatting — the algebra pins VALUES; presentation belongs to
//    the render tier, which knows the locale and the column width and this does not.
// ---------------------------------------------------------------------------

/// The fixed scalar-function set a `ColExpr` may apply (spec §2).
type ScalarFn =
    | Abs
    | Round
    | Floor
    | Ceil
    | Length
    | Lower
    | Upper
    | Substr
    | DatePart
    // Phase 90 — string building + the pinned day-delta.
    | Concat
    | Trim
    | Replace
    | DateDiffDays
    // Phase 101 — the closed-set edges.
    /// The non-negative square root. `Float`-valued; a NEGATIVE argument is `Null`, matching the
    /// pinned `Div`-by-zero rule (the strand answers a mathematically-undefined result with `Null`,
    /// never a `NaN` the canonical wire cannot even carry).
    | Sqrt
    /// SQL `LEAST` — the smallest of its variadic arguments by the pinned cell ordering, returned as
    /// the winning cell (source type preserved). Any null argument propagates, as `Concat`'s does;
    /// compose `Coalesce` for a treat-null-as-floor idiom. Named `Least`/`Greatest` rather than
    /// `Min`/`Max` because `AggFn` already owns those two names in this namespace.
    | Least
    /// SQL `GREATEST` — `Least`'s pair.
    | Greatest
    /// The 0-based ordinal index of the first occurrence of the second argument in the first, or `-1`
    /// when absent (an empty needle is `0`). 0-based deliberately: `Substr` is 0-based here, so
    /// `Substr(s, IndexOf(s, t), n)` composes — the 1-based SQL `POSITION` convention would not.
    | IndexOf
    // Phase 557 (D43) — the power functions, each exact on every host since Phase 594 (D54).
    /// `Pow(base, exponent)`. An INTEGER exponent (an `Int` cell) runs the one pinned routine —
    /// binary exponentiation over IEEE-754 multiplication, one reciprocal for a negative exponent
    /// (`DataFrame.powInt`) — so the bits are the same on every host; an `Int` base under an
    /// exponent `>= 0` answers an `Int` and refuses int32 overflow by name, as `Mul` does, and under a
    /// negative one answers the float reciprocal. A FLOAT exponent reads the special-value table
    /// (`Elementary.powTable`) first, then the pinned `Elementary.pow` (D52), the same bits on every
    /// host. Outside the reals' domain — a finite negative base under
    /// a non-integer exponent, a zero base under a negative one — the answer is `Null`, as `Div` by
    /// zero is; a NaN operand propagates as D16's one NaN. A `Decimal` operand is refused by name, as
    /// `Sqrt` refuses it.
    | Pow
    /// `e` raised to the operand: the pinned `Elementary.exp`, the same bits on every host. Overflow is
    /// `Inf` and underflow `0`, both decided by the table before the routine is called. A `Decimal`
    /// operand is refused by name.
    | Exp
    /// The natural logarithm: the pinned `Elementary.ln`, the same bits on every host; `Null` at zero
    /// and below, as `Sqrt` is below zero; `0` exactly at `1`, `Inf` at `Inf`. A `Decimal` operand is refused by name.
    | Ln
    /// The base-10 logarithm, on `Ln`'s terms.
    | Log10
    // Phase 866 (`docs/decisions/D0866.1.md`) — the specification's `dateTrunc` (its D11).
    /// `DateTrunc(unit, expr)`: the first day of the unit containing `expr`'s day, always a `Date`.
    /// `unit` is one of `"year"`, `"quarter"`, `"month"`, `"week"` (the Monday on or before) and
    /// `"day"`, compared byte for byte; `expr` is a `Date`, or a `Timestamp` read as its UTC
    /// calendar day (the day `Cast(DateType, _)` gives it). A null `expr` is `Null` whatever the
    /// unit; any other unit, a null or non-string unit, or an `expr` that is neither a date nor an
    /// instant is a `TypeError`. The week of `0000-01-01` and `0000-01-02` begins before the first
    /// day a date holds and is refused `OverflowError`.
    | DateTrunc

/// A binary operator: arithmetic, comparison, or logical. Null propagates through arithmetic +
/// comparison (any null operand ⇒ null); the logical pair is three-valued (Kleene).
type BinOp =
    | Add
    | Sub
    | Mul
    | Div
    | Mod
    | Eq
    | Ne
    | Lt
    | Le
    | Gt
    | Ge
    | And
    | Or
    // Phase 90 — Ordinal substring predicates (Str × Str → Bool, null-propagating).
    | Contains
    | StartsWith
    | EndsWith

/// The grain of a `ColExpr.Now` reading (Phase 125) — the two `Cell` cases that can hold a clock
/// reading, and no more.
///
/// **Why there is no `hour` / `quarter` / `week` ladder.** A grain has to land in a cell, and the
/// columnar model has exactly two that carry a moment: `Cell.Date` (`YYYY-MM-DD`) and
/// `Cell.Timestamp` (`YYYY-MM-DDThh:mm:ssZ`), both canonical ISO-8601 strings. A finer or coarser
/// grain would be vocabulary with no semantics — admitted by the type, meaningless to every
/// evaluator. Truncating an existing moment to a period is a scalar function's job: `ScalarFn.DateTrunc`.
[<RequireQualifiedAccess>]
type NowGrain =
    /// A calendar day: `Cell.Date`, `YYYY-MM-DD`.
    | Date
    /// An instant: `Cell.Timestamp`, `YYYY-MM-DDThh:mm:ssZ`.
    | Timestamp

/// Wire tags for `NowGrain`.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module NowGrain =

    let tag (g: NowGrain) : string =
        match g with
        | NowGrain.Date -> "date"
        | NowGrain.Timestamp -> "timestamp"

    let ofTag (s: string) : NowGrain option =
        match s with
        | "date" -> Some NowGrain.Date
        | "timestamp" -> Some NowGrain.Timestamp
        | _ -> None

    /// Both tags, for a decoder's `UnknownType` enumeration (GP5 — a closed set names its
    /// alternatives when it refuses).
    let allTags: string list = [ "date"; "timestamp" ]

/// The clock seam (Phase 125): a pinned reading per grain.
///
/// Core is FSharp.Core-only and Fable-clean (GP3), so it holds no platform clock and never will —
/// the host supplies one. That is not merely a portability constraint: a pipeline that silently
/// picked up wall-clock time at evaluation would not be reproducible, and its cross-host parity
/// claim would not be falsifiable. PINNING the clock is what makes `Now` deterministic, and what
/// `Conformance.nowLaws` certifies.
type ClockWitness = NowGrain -> Cell

/// A SCALAR SLOT in a `Transform` verb (Phase 125): a pinned literal, or a named parameter resolved
/// per evaluation from the same binding environment `ColExpr.Param` reads.
///
/// **Why this exists rather than `ColExpr` at those slots.** A `Limit`'s count and a `SortKey`'s
/// column are positions with no row in scope, so `Col "x"` there is an expression the type would
/// admit and no evaluator could mean; the same goes for every other `ColExpr` case. Default-deny by
/// shape (GP5) says the type admits what the position means and nothing else, and at a scalar slot
/// that is exactly two things.
///
/// **Why it is Core's type rather than each host's.** The alternative is a host-side
/// pre-substitution: a parallel structure carrying "this slot is really a param", maintained
/// outside Core's type at every conformant host, and agreeing with the others only by discipline.
/// One closed type in the shared substrate is what makes the wire form, the param census and the
/// unbound-param refusal one answer instead of five.
///
/// `RequireQualifiedAccess` because `Lit` and `Param` are already `ColExpr` cases in this
/// namespace: `Slot.Lit 10` never shadows `Lit (Int 10)`.
[<RequireQualifiedAccess>]
type Slot<'T> =
    /// The value itself — what every slot held before this type existed.
    | Lit of 'T
    /// A named parameter, resolved from the evaluation env. Unbound at evaluation is a strict
    /// `EvalError.UnboundParam`; bound to a cell of the wrong shape is an `EvalError.TypeError`
    /// naming the slot. It shares the scalar params' namespace, so `Transform.paramsOf` reports it
    /// and a host's dependency edges, reactivity and unbound-param pruning pick it up with no new
    /// call.
    | Param of name: string

/// Pure, total derivations over a scalar slot.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Slot =

    /// The param name this slot references, if any.
    let paramName (s: Slot<'T>) : string list =
        match s with
        | Slot.Lit _ -> []
        | Slot.Param n -> [ n ]

    /// Is this slot still a param? (`true` ⇒ the value is not known without an env.)
    let isParam (s: Slot<'T>) : bool =
        match s with
        | Slot.Lit _ -> false
        | Slot.Param _ -> true

    /// The literal, when the slot holds one.
    let tryLit (s: Slot<'T>) : 'T option =
        match s with
        | Slot.Lit v -> Some v
        | Slot.Param _ -> None

/// How an exact value is brought to a stated number of decimal places (Phase 277). The seven modes
/// of the well-known set — `java.math.RoundingMode` names the same seven — complete on purpose:
/// widening a closed union later is breaking, so the vocabulary ships whole. A mode is a VALUE of
/// this type, so an unknown mode is unrepresentable; its spelling exists only in the wire codec.
///
/// `RequireQualifiedAccess` because `Floor` is already a `ScalarFn` case in this namespace:
/// `RoundingMode.Floor` never shadows it.
[<RequireQualifiedAccess>]
type RoundingMode =
    /// Ties to the even neighbour (banker's rounding).
    | HalfEven
    /// Ties away from zero — the rule `Round` has always pinned.
    | HalfUp
    /// Ties toward zero.
    | HalfDown
    /// Away from zero.
    | Up
    /// Toward zero (truncation).
    | Down
    /// Toward positive infinity.
    | Ceiling
    /// Toward negative infinity.
    | Floor

/// A rounding policy (Phase 277): a SCALE — decimal places, a literal or a named param, as
/// `Limit`'s count is — and a MODE. Typed, so an invalid policy cannot be written: the scale is an
/// integer slot (refused by name at evaluation outside `0 .. 1000`) and the mode one of seven.
type Rounding =
    { Scale: Slot<int>; Mode: RoundingMode }

/// How `ColExpr.Interpolate` reads between two neighbouring knots (Phase 596, `DECISIONS.md` D48).
/// Every kind is exact at a knot and is computed from additions, subtractions, multiplications and
/// divisions only, in a pinned order, so its bytes are the same on every host.
///
/// `RequireQualifiedAccess` because the names are ordinary words other unions may want.
[<RequireQualifiedAccess>]
type InterpKind =
    /// The straight line between the two knots: `y0 + (y1 - y0) * ((x - x0) / (x1 - x0))`.
    | Linear
    /// The left knot's value, held until the next knot: a right-continuous step.
    | Step
    /// The monotone cubic Hermite curve of Fritsch and Carlson, with the slope rule pinned in D48:
    /// monotone wherever the knot data are, and flat on a segment whose two knots are equal.
    | MonotoneCubic

/// What `ColExpr.Interpolate` answers for an operand outside its knots' range (Phase 596).
///
/// `RequireQualifiedAccess` because `Null` is already a `Cell` case in this namespace.
[<RequireQualifiedAccess>]
type InterpOutside =
    /// The nearest end knot's value.
    | Clamp
    /// `Null`.
    | Null

/// A scalar expression over a row's columns + literals — the `ColExpr` algebra (spec §2).
type ColExpr =
    | Col of string
    | Lit of Cell
    /// A named parameter resolved per-evaluation from the host's binding environment (Phase 77):
    /// a UI filter chip's current value, a state slot, a host threshold. Core stays domain-agnostic
    /// (GP6) — a param is a named `Cell`; *who* binds it is the host's business. Strict: an unbound
    /// `Param` is an `EvalError.UnboundParam`, never a throw. Lenient "unset ⇒ no constraint" idioms
    /// are host-side policy, implemented by pruning steps whose params are unbound (via `paramsOf`).
    | Param of name: string
    | Binary of BinOp * ColExpr * ColExpr
    | Not of ColExpr
    | Coalesce of ColExpr list
    | Case of cases: (ColExpr * ColExpr) list * elseExpr: ColExpr
    | Cast of ColumnType * ColExpr
    | ApplyFn of ScalarFn * ColExpr list
    /// SQL three-valued membership (Phase 90): subject null => null; any equal item => true; no
    /// match with a null item => null; else false. Literal-list multi-select; list-valued Params
    /// are a deferred design (a Param is a scalar Cell).
    | InList of ColExpr * ColExpr list
    /// The honest presence test (Phase 90) — total: always Bool, never null.
    | IsNull of ColExpr
    /// A LIST-valued named parameter membership test (Phase 91) — the multi-select-chip binding.
    /// Resolves by SUBSTITUTION (`substituteListParams`: `InParam(x, n)` -> `InList(x, literals)`),
    /// mirroring how scalar `Param`s resolve via `substitute`; one that reaches evaluation unbound
    /// is a strict `UnboundParam`. Wire: `{"$type":"in","expr":...,"param":"<name>"}` — the same
    /// `in` tag as the literal form, with `param` in place of `items` (exactly one of the two).
    | InParam of ColExpr * name: string
    /// A `now` literal at the declared grain (Phase 125) — a pipeline names the current moment
    /// itself, instead of a host threading a param by hand for it at every site.
    ///
    /// Resolves by SUBSTITUTION against a pinned `ClockWitness` (`ColExpr.substituteNow` /
    /// `Transform.substituteNow`, and the `…At` evaluator entry points that call them) — the same
    /// seam `InParam` resolves through, reused rather than joined by a second mechanism. One that
    /// reaches evaluation unresolved is a strict `EvalError.UnpinnedClock`, never a silent reading
    /// of the host's real clock: Core owns no clock, and a pipeline whose answer depends on when it
    /// ran is not reproducible and its parity claim is not falsifiable.
    ///
    /// Wire: `{"$type":"now","grain":"date"|"timestamp"}`.
    | Now of grain: NowGrain
    /// The quotient of two EXACT numbers, correctly rounded to `rounding` (Phase 277). The exact
    /// quotient of two decimals is not a finite decimal in general — a third has no finite
    /// expansion — so division of exact values always names its rounding: computed by exact long
    /// division to the scale, the remainder deciding the last digit under the mode, never a double
    /// rounding. Operands are `Decimal` or `Int` (an int promotes); a `Float` is refused by name
    /// (`Cast` first). The answer is a `Decimal`; a zero divisor answers `Null`, as `Div` does; a
    /// null operand propagates. Evaluation order: the scale, the dividend, the divisor.
    ///
    /// Wire: `{"$type":"quotient","dividend":…,"divisor":…,"rounding":{"mode":…,"scale":…}}`.
    | Quotient of dividend: ColExpr * divisor: ColExpr * rounding: Rounding
    /// An exact number brought to `rounding` (Phase 277) — the one general place a decimal loses
    /// digits. The operand is a `Decimal` or an `Int` (an int promotes); a `Float` is refused by
    /// name. The answer is a `Decimal`; a null operand propagates. `Round`, `Floor` and `Ceil` over a
    /// decimal are its scale-0 specialisations under `HalfUp`, `Floor` and `Ceiling`.
    ///
    /// Wire: `{"$type":"rounded","expr":…,"rounding":{"mode":…,"scale":…}}`.
    | Rounded of ColExpr * Rounding
    /// The operand brought to `unit` (Phase 429, `DECISIONS.md` D29) — the one explicit conversion
    /// between two units of one dimension, and the one way to give a literal or an unconstrained
    /// column a unit. Resolved by SUBSTITUTION against the step's schema before evaluation
    /// (`DataFrame.resolveUnits`), as `InParam` and `Now` are: over an operand that states no unit it
    /// is a TAG, `Cast(FloatType, operand)` under `unit`; over an operand of a compatible unit it is
    /// `Cast(FloatType, operand) * factor`, the exact ratio `Unit.conversionFactor` gives, as a float
    /// literal; over an operand of another dimension it is refused by name (`EvalError.UnitMismatch`).
    /// A conversion therefore always answers a `Float` (a measurement), a null operand propagates,
    /// and a decimal operand is cast as `Cast(FloatType, …)` casts it — a caller that needs the exact
    /// product writes `Quotient` with the factor itself.
    ///
    /// Wire: `{"$type":"convert","expr":…,"unit":"<canonical unit text>"}`.
    | Convert of ColExpr * unit: UnitOfMeasure
    /// A parameter of the named function whose body this is (Phase 596, `DECISIONS.md` D48) — the
    /// one way a `FnDef`'s body reads its input, as `Col` is the way a step reads a row. It exists
    /// only inside a definition: expansion (`FnDef.expand`) replaces every one with the call's
    /// argument, so one that reaches evaluation is refused by name (`EvalError.FunctionError`).
    ///
    /// Wire: `{"$type":"arg","name":"<parameter>"}`.
    | Arg of name: string
    /// A call of a function the pipeline defines (Phase 596, D48): its arguments bind the
    /// definition's parameters in order, and a parameter left without one takes its default.
    /// Resolved by EXPANSION before evaluation (`FnDef.expand`), as `Now` and `InParam` are
    /// resolved by substitution: the call is replaced by the definition's body with every `Arg`
    /// replaced by its argument, so typing, units, exactness and incremental behaviour are exactly
    /// the body's and nothing new reaches the evaluator. One that reaches evaluation unexpanded is
    /// refused by name (`EvalError.FunctionError`).
    ///
    /// Wire: `{"$type":"invoke","name":"<function>","args":[…]}` — `invoke`, because `call` has been a
    /// lenient spelling of `apply` since Phase 93.
    | Call of name: string * args: ColExpr list
    /// The operand read through a curve given as data (Phase 596, D48): `knots` are `(x, y)` pairs
    /// with strictly increasing, finite `x` and finite `y` — at least two — and `kind` says how the
    /// curve runs between them. An operand outside the knots' range takes `outside`. The operand is
    /// an `Int` or a `Float` (an int promotes); a `Decimal` is refused by name (`Cast` first) and a
    /// null operand propagates. The answer is a `Float`, the knot's own `y` at a knot exactly, and a
    /// NaN operand answers NaN. Knots that break the rule are refused by name when the step resolves
    /// (`EvalError.InvalidKnots`).
    ///
    /// Wire: `{"$type":"interpolate","expr":…,"knots":[[x,y],…],"kind":"linear"|"step"|"monotoneCubic",
    /// "outside":"clamp"|"null"}`.
    | Interpolate of ColExpr * knots: (float * float) list * kind: InterpKind * outside: InterpOutside
    /// `Interpolate` whose knots are a LIST-valued named parameter (Phase 744, `docs/decisions/D0744.1.md`)
    /// — the curve a control's value states, read by the pipeline rather than spliced into it. It is to
    /// `Interpolate` what `InParam` is to `InList`: it resolves by SUBSTITUTION, through the same seam
    /// (`substituteListParams`), into `Interpolate` with the bound knots, so everything after
    /// substitution — the knot rule (`EvalError.InvalidKnots` when the step resolves), typing, units,
    /// totality and every answer — is the literal form's. The value is the cells `x0, y0, x1, y1, …`, two
    /// to a knot, each an `Int` (read as its float) or a `Float`; a value of any other shape is bound as
    /// `InterpolateBound` (Phase 756), and one left unbound that reaches evaluation is a strict
    /// `EvalError.UnboundParam` naming it. It shares the scalar params' namespace, so `paramsOf` reports it.
    ///
    /// Wire: `{"$type":"interpolate","expr":…,"param":"<name>","kind":…,"outside":…}` — the same
    /// `interpolate` tag as the literal form, with `param` in place of `knots` (exactly one of the two).
    | InterpolateParam of ColExpr * name: string * kind: InterpKind * outside: InterpOutside
    /// A knot parameter bound to `value` (Phase 756, `docs/decisions/D0756.1.md`) — what
    /// `substituteListParams` writes for `InterpolateParam(x, name, kind, outside)` bound to cells that are
    /// no knot list (an odd count, or a cell neither an `Int` nor a `Float`), so the wrong shape reaches
    /// evaluation as a scalar slot's does. The step refuses it with its other static refusals as an
    /// `EvalError.TypeError` naming the parameter and the shape it expected. Its value is read as
    /// `InterpolateParam`'s is, so one built over a knot list is that curve, under the knot rule. Bound,
    /// it names no parameter to `paramsOf`.
    ///
    /// Wire: `{"$type":"interpolate","expr":…,"kind":…,"outside":…,"param":"<name>","value":[<cell>,…]}` —
    /// `InterpolateParam`'s document with the bound cells, each in a `lit` expression's `cell` form.
    | InterpolateBound of ColExpr * name: string * value: Cell list * kind: InterpKind * outside: InterpOutside

/// One aggregate in a `GroupBy` / `Pivot`: an output `Name`, the aggregate `Fn`, over column `Of`;
/// for the four weighted aggregates (`Column.isWeighted`: `WeightedSum`, `WeightedMean`,
/// `WeightedVariance`, `EffectiveN`; Phase 617, `docs/decisions/D0617.1.md`), the `Weight` column
/// read beside it, which every other aggregate leaves `None`. A weighted `Fn` without a `Weight`, or
/// a `Weight` on any other `Fn`, is refused before a row is read (`EvalError.AggError`).
///
/// Wire: `{"name":…,"fn":…,"of":…}`, with `"weight":"<column>"` only when `Weight` is `Some` (D57's
/// rule: no existing pipeline's bytes move).
type Agg =
    { Name: string
      Fn: AggFn
      Of: string
      Weight: string option }

/// What an `Agg` reads (Phase 617).
module Agg =
    /// The columns an aggregate reads, in order: its source `Of`, then its `Weight` where it has one.
    let reads (a: Agg) : string list = a.Of :: Option.toList a.Weight

/// A window step's specification (spec §2 — `Window`).
type WindowSpec =
    { PartitionBy: string list
      OrderBy: (string * SortDir) list
      Fn: WindowFn
      Of: string
      As: string }

/// A pivot step's specification (spec §2 — `Pivot`).
type PivotSpec =
    { Index: string list
      On: string
      Values: string
      Agg: AggFn }

/// One parameter of a named function (Phase 596, `DECISIONS.md` D48): its name, read in the body
/// as `Arg name`, and the value a call that passes no argument for it takes. A default is a `Slot`:
/// a literal cell, or a named parameter of the pipeline resolved from the evaluation env as any
/// `Param` is — so a Hill curve's exponent and half-saturation point can be bound per evaluation.
/// A parameter with no default must be passed.
type FnParam =
    { Name: string
      Default: Slot<Cell> option }

/// A named function a pipeline carries as data (Phase 596, D48): parameters and a body. The body
/// reads its parameters through `Arg` and never reads a column; it may read a pipeline `Param`, a
/// literal, and call another function the pipeline defines. A pipeline carries its own definitions
/// (`Transform.Define`); there is no shared registry (D11 of the accepted plan).
type FnDef =
    { Name: string
      Params: FnParam list
      Body: ColExpr }

/// The slot bindings a spec's `substituteSlots` shares: an int slot and (Phase 621) a seed slot, each
/// bound from an int cell of the env where it names a param one binds.
module internal SlotBinding =

    let bindInt (env: Map<string, Cell>) (s: Slot<int>) : Slot<int> =
        match s with
        | Slot.Param n ->
            match Map.tryFind n env with
            | Some(Int v) -> Slot.Lit v
            | _ -> s
        | Slot.Lit _ -> s

    let bindSeed (env: Map<string, Cell>) (s: Slot<int64>) : Slot<int64> =
        match s with
        | Slot.Param n ->
            match Map.tryFind n env with
            | Some(Int v) -> Slot.Lit(int64 v)
            | _ -> s
        | Slot.Lit _ -> s

/// Which table a `KMeans` step answers (Phase 621, `DECISIONS.md` D76). Every one has a closed
/// schema, decided before any row is read.
[<RequireQualifiedAccess>]
type KMeansOutput =
    /// The step's input rows, in order, with a `cluster` column appended: the row's cluster, numbered
    /// from one in the order the clusters were seeded.
    | Assignments
    /// One row per group and cluster: the group keys, `cluster`, one column per feature holding the
    /// centre's coordinate (in the space the clustering ran in), `size` and `withinSS`.
    | Centres
    /// One row per group: the group keys, `k`, `restarts`, `iterations`, `withinSS` (the total),
    /// `converged`, `seed`, and `silhouette` where the spec asks for it.
    | Summary

/// A clustering a pipeline computes (Phase 621, D76): k-means over named features, seeded from the
/// pinned generator `Fuaran.Compute.Elementary.Rng`, so the same spec over the same rows answers the
/// same bytes on every host. One clustering per group of `GroupBy` (none: one over every row); group
/// `g`, in first-appearance order, draws stream `g` of the seed. The types of this phase's two steps
/// stand before `FitSpec` so a record written or read by field name alone (`GroupBy`, `Output`) still
/// resolves to the fit's, as it did before they existed.
type KMeansSpec =
    {
        /// The grouping columns; one clustering per group, groups in first-appearance order.
        GroupBy: string list
        /// The named features, each numeric (int, float or decimal, read as its float). A null or a
        /// non-finite feature is refused by name: the pipeline filters first.
        Features: (string * ColExpr) list
        /// Whether each feature is centred and scaled within its group — `(x − mean) / sd`, `sd` over
        /// `n − 1`, a constant feature answering zero — before any distance is read.
        Standardise: bool
        /// The number of clusters: at least two, at most the group's rows.
        K: Slot<int>
        /// How many seedings are run, each to convergence; the lowest total within-cluster sum of
        /// squares is answered, a tie to the earliest. At least one.
        Restarts: int
        /// The most assignment passes one seeding runs. At least one.
        MaxIterations: int
        /// The seed. REQUIRED, with no default, so a run is replayable by construction. A param binds
        /// an int cell.
        Seed: Slot<int64>
        /// Whether `Summary` states the mean silhouette width, which reads every pair of a group's rows.
        Silhouette: bool
        Output: KMeansOutput
    }

/// Construction and derivations of a `KMeansSpec` (Phase 621).
[<RequireQualifiedAccess>]
module KMeansSpec =

    /// `k` clusters of `features` from `seed`: ungrouped, unstandardised, one seeding of at most 100
    /// passes, answering the assignments.
    let create (features: (string * ColExpr) list) (k: int) (seed: int64) : KMeansSpec =
        { GroupBy = []
          Features = features
          Standardise = false
          K = Slot.Lit k
          Restarts = 1
          MaxIterations = 100
          Seed = Slot.Lit seed
          Silhouette = false
          Output = KMeansOutput.Assignments }

    /// Every expression the spec carries: the features, in order.
    let exprs (spec: KMeansSpec) : ColExpr list = spec.Features |> List.map snd

    /// The spec with `f` applied to every expression it carries.
    let mapExprs (f: ColExpr -> ColExpr) (spec: KMeansSpec) : KMeansSpec =
        { spec with
            Features = spec.Features |> List.map (fun (n, e) -> n, f e) }

    /// The params the spec's slots name: `K`, then the seed.
    let slotParams (spec: KMeansSpec) : string list =
        Slot.paramName spec.K @ Slot.paramName spec.Seed

    /// The spec with every slot param bound to an int cell in `env` replaced by its literal.
    let substituteSlots (env: Map<string, Cell>) (spec: KMeansSpec) : KMeansSpec =
        { spec with
            K = SlotBinding.bindInt env spec.K
            Seed = SlotBinding.bindSeed env spec.Seed }

/// Which table a `Bootstrap` step answers (Phase 621, `DECISIONS.md` D76).
[<RequireQualifiedAccess>]
type BootstrapOutput =
    /// One row per group and replicate: the group keys, `replicate` (from one), then one column per
    /// aggregate, typed as a `GroupBy` would type it.
    | Replicates
    /// One row per group and aggregate: the group keys, `aggregate`, `estimate` (the aggregate over
    /// the group's own rows), `std_error` (the standard deviation of the replicates) and, where the
    /// spec states a level, `lower` and `upper`, the percentile interval.
    | Summary

/// A resampling a pipeline computes (Phase 621, D76): per group and replicate, as many draws with
/// replacement as the group has rows (or, with `Cluster`, as it has clusters, each drawn whole), then
/// the aggregates over the draw. Seeded from the pinned generator, group `g` drawing stream `g` of
/// the seed, so a replicate is the same rows on every host.
type BootstrapSpec =
    {
        /// The grouping columns; one resampling per group, groups in first-appearance order.
        GroupBy: string list
        /// The column whose values name the units drawn, if any: every row of a drawn value is in the
        /// replicate. A null in it is refused by name.
        Cluster: string option
        /// The number of replicates: at least one.
        Replicates: Slot<int>
        /// The seed. REQUIRED, with no default. A param binds an int cell.
        Seed: Slot<int64>
        /// The aggregates computed over every replicate: `GroupBy`'s vocabulary.
        Aggregates: Agg list
        /// The two-sided coverage of `Summary`'s percentile interval, strictly between zero and one, if
        /// it states one.
        Level: float option
        Output: BootstrapOutput
    }

/// Construction and derivations of a `BootstrapSpec` (Phase 621).
[<RequireQualifiedAccess>]
module BootstrapSpec =

    /// `replicates` resamples of every row from `seed`, ungrouped, answering each replicate's
    /// `aggregates`.
    let create (aggregates: Agg list) (replicates: int) (seed: int64) : BootstrapSpec =
        { GroupBy = []
          Cluster = None
          Replicates = Slot.Lit replicates
          Seed = Slot.Lit seed
          Aggregates = aggregates
          Level = None
          Output = BootstrapOutput.Replicates }

    /// The params the spec's slots name: the replicate count, then the seed.
    let slotParams (spec: BootstrapSpec) : string list =
        Slot.paramName spec.Replicates @ Slot.paramName spec.Seed

    /// The spec with every slot param bound to an int cell in `env` replaced by its literal.
    let substituteSlots (env: Map<string, Cell>) (spec: BootstrapSpec) : BootstrapSpec =
        { spec with
            Replicates = SlotBinding.bindInt env spec.Replicates
            Seed = SlotBinding.bindSeed env spec.Seed }

/// A Largest-Triangle-Three-Buckets reduction of an ordered series (Phase 852, `D852.1`): the step keeps
/// at most about `Threshold` of its input rows, whole and in order, chosen so the line through them keeps
/// the series' shape. `X` is numeric (int, int64, float or decimal) or temporal (date or timestamp) and
/// never decreases down the rows; `Y` is numeric. A row whose `X` or `Y` is null is a gap and a row the
/// `Withheld` column marks `true` is withheld: neither is ever reduced over, both split the series into
/// segments each reduced on its own, the first row of each run of gap rows and every withheld row are
/// kept, and no kept row is a value the input did not hold.
type LttbSpec =
    {
        /// The ordering column: numeric or temporal, never decreasing over the rows that hold it.
        X: string
        /// The value column: numeric.
        Y: string
        /// How many rows the reduction aims at: at least three. A param binds an int cell.
        Threshold: Slot<int>
        /// The bool column whose `true` marks a withheld row, if any. A null in it is not withheld.
        Withheld: string option
    }

/// Construction and derivations of an `LttbSpec` (Phase 852).
[<RequireQualifiedAccess>]
module LttbSpec =

    /// `y` over `x` reduced to about `threshold` rows, with no withheld column.
    let create (x: string) (y: string) (threshold: int) : LttbSpec =
        { X = x
          Y = y
          Threshold = Slot.Lit threshold
          Withheld = None }

    /// The params the spec's slot names: the threshold.
    let slotParams (spec: LttbSpec) : string list = Slot.paramName spec.Threshold

    /// The spec with its threshold bound to an int cell in `env` where it names a param one binds.
    let substituteSlots (env: Map<string, Cell>) (spec: LttbSpec) : LttbSpec =
        { spec with
            Threshold = SlotBinding.bindInt env spec.Threshold }

/// An envelope reduction of an ordered series (Phase 852, `D852.1`): the `X` range is cut into `Buckets`
/// equal spans, and each span keeps four of its rows — the first, the one with the least `Y`, the one with
/// the greatest `Y` and the last — whole and in order, so the band a chart draws keeps every spike and
/// trough. `X`, `Y`, gaps and withheld rows read as `LttbSpec` states them: a segment between gaps is
/// binned on its own over the one grid, the first row of each run of gap rows and every withheld row are
/// kept, and no kept row is a value the input did not hold.
type EnvelopeBinSpec =
    {
        /// The ordering column: numeric or temporal, never decreasing over the rows that hold it.
        X: string
        /// The value column: numeric.
        Y: string
        /// How many equal spans the `X` range is cut into: at least one. A param binds an int cell.
        Buckets: Slot<int>
        /// The bool column whose `true` marks a withheld row, if any. A null in it is not withheld.
        Withheld: string option
    }

/// Construction and derivations of an `EnvelopeBinSpec` (Phase 852).
[<RequireQualifiedAccess>]
module EnvelopeBinSpec =

    /// `y` over `x` reduced to the envelope of `buckets` equal spans, with no withheld column.
    let create (x: string) (y: string) (buckets: int) : EnvelopeBinSpec =
        { X = x
          Y = y
          Buckets = Slot.Lit buckets
          Withheld = None }

    /// The params the spec's slot names: the bucket count.
    let slotParams (spec: EnvelopeBinSpec) : string list = Slot.paramName spec.Buckets

    /// The spec with its bucket count bound to an int cell in `env` where it names a param one binds.
    let substituteSlots (env: Map<string, Cell>) (spec: EnvelopeBinSpec) : EnvelopeBinSpec =
        { spec with
            Buckets = SlotBinding.bindInt env spec.Buckets }

/// The error distribution a `Fit` assumes (Phase 592, `DECISIONS.md` D5 of the accepted plan): one
/// verb, the family and the link as data. `Gaussian` under `FitLink.Identity` is ordinary least
/// squares; every other admitted pair is a generalised linear model fitted by IRLS through
/// `Fuaran.Compute.Regression.Glm` — `Poisson` and `Gamma` (Phase 595), `Tweedie` and
/// `QuasiPoisson` (Phase 598), the binomials, inverse Gaussian and the negative binomial under the
/// whole link set (Phase 600, `DECISIONS.md` D58), the pairs `Glm.admitted` names. The wire refuses a
/// pair outside that table when it decodes; one built in memory is refused by name when the step runs
/// (`EvalError.UnsupportedFit`).
[<RequireQualifiedAccess>]
type FitFamily =
    | Gaussian
    | Poisson
    | Gamma
    /// The Tweedie family with variance power `power` (`V(μ) = μ^power`): a power strictly between
    /// zero and one, or not finite, is refused when the step resolves (Phase 598, D57).
    | Tweedie of power: float
    /// Poisson's mean model and iterations, the dispersion estimated (Phase 598).
    | QuasiPoisson
    /// `V(μ) = μ(1 − μ)`, the response a proportion in `[0, 1]`, trials carried as the prior weights
    /// (Phase 600).
    | Binomial
    /// The binomial mean model and iterations, the dispersion estimated (Phase 600).
    | QuasiBinomial
    /// `V(μ) = μ³` (Phase 600).
    | InverseGaussian
    /// `V(μ) = μ + μ²/θ` (Phase 600): `Some θ` fits at that θ; `None` estimates it by maximum likelihood,
    /// and the `Summary` table states it.
    | NegativeBinomial of theta: float option

/// The link function a `Fit` relates the linear predictor to the mean through (Phase 592; the whole
/// set from Phase 600, `DECISIONS.md` D58).
[<RequireQualifiedAccess>]
type FitLink =
    | Identity
    | Log
    | Logit
    | Probit
    | Cloglog
    | Inverse
    | InverseSquare
    | Sqrt

/// The iteration control of a `Fit` (Phase 592): the most iterations and the convergence tolerance,
/// each a `Slot` so a host can bind them per evaluation. Ordinary least squares solves in one pass and
/// reads neither, but both are checked when the step resolves, so a pipeline is refused for an
/// out-of-range control whichever family it names.
type FitControl =
    { MaxIter: Slot<int>; Tol: Slot<float> }

/// Which table a `Fit` step answers (Phase 592). Every one has a closed schema, decided before any row
/// is read.
[<RequireQualifiedAccess>]
type FitOutput =
    /// One row per group and term: the group keys, `term`, `estimate`, `std_error`, `t` and `unit`.
    | Coefficients
    /// One row per group: the group keys, `n`, `df`, `sigma`, `r2`, `rank`, `deviance`,
    /// `null_deviance`, `dispersion`, `iterations` and `converged`.
    | Summary
    /// The step's input rows, in order, with a `fitted` column appended.
    | Fitted
    /// The step's input rows, in order, with a `residual` column appended.
    | Residuals

/// Which standard errors a `Fit` states in its `Coefficients` table's `std_error` and `t` (Phase 598,
/// `DECISIONS.md` D57): the classical `√(φ · diag((RᵀR)⁻¹))`, or a heteroskedasticity-consistent
/// ("sandwich") variant, HC0 to HC3.
[<RequireQualifiedAccess>]
type FitStdErrors =
    /// `√(φ · diag((RᵀR)⁻¹))` over the final solve's `R`.
    | Classical
    /// White's sandwich: `(RᵀR)⁻¹ · Σ ψᵢψᵢᵀ · (RᵀR)⁻¹`, `ψᵢ` row `i`'s score.
    | HC0
    /// HC0 scaled by `n / (n − rank)`.
    | HC1
    /// Each score divided by `√(1 − hᵢ)`, `hᵢ` the row's leverage.
    | HC2
    /// Each score divided by `1 − hᵢ`.
    | HC3

    /// The variant a caller that asks for robust standard errors without naming one is given: `HC3`
    /// (`DECISIONS.md` D57; wire spelling `robust`, which decodes to `hc3`).
    static member Robust: FitStdErrors = FitStdErrors.HC3

/// A regression a pipeline fits (Phase 592; plan §2.4, `DECISIONS.md` of this phase). The response is
/// a column; each predictor is a named `ColExpr`, so an interaction is a `Mul` and a polynomial an
/// integer `Pow`; a string or boolean predictor is a categorical term, one-hot coded against its first
/// level in the cell order. One fit per group of `GroupBy` (none: one fit over every row).
type FitSpec =
    {
        /// The response column: int, float or decimal. A decimal response is estimated through
        /// `Cast(FloatType, Col response)` and every output stated against it is computed in decimal.
        Response: string
        /// The named terms, in coefficient order after the intercept.
        Predictors: (string * ColExpr) list
        /// Whether the design carries the `(Intercept)` column, first.
        Intercept: bool
        /// The grouping columns; one fit per group, groups in first-appearance order.
        GroupBy: string list
        /// The prior weights column, if any: finite and not negative; a zero weight row is in the
        /// design but not counted.
        Weights: string option
        /// An offset added to the linear predictor, if any (its coefficient fixed at one).
        Offset: ColExpr option
        /// A ridge penalty `λ ≥ 0`, if any: one row of `√λ` per non-intercept column, in column order,
        /// folded in after the data rows.
        Ridge: Slot<float> option
        Family: FitFamily
        Link: FitLink
        Control: FitControl
        Output: FitOutput
        /// The standard errors the `Coefficients` table states (Phase 598): classical unless a
        /// sandwich variant is named.
        StdErrors: FitStdErrors
    }

/// Construction and derivations of a `FitSpec` (Phase 592).
[<RequireQualifiedAccess>]
module FitSpec =

    /// The control a spec takes unless it says otherwise: at most 25 iterations, tolerance `1e-8`
    /// (`DECISIONS.md` D49 item 13).
    let defaultControl: FitControl =
        { MaxIter = Slot.Lit 25
          Tol = Slot.Lit 1e-8 }

    /// Ordinary least squares of `response` on `predictors`, with an intercept, ungrouped, unweighted,
    /// answering the coefficients.
    let ols (response: string) (predictors: (string * ColExpr) list) : FitSpec =
        { Response = response
          Predictors = predictors
          Intercept = true
          GroupBy = []
          Weights = None
          Offset = None
          Ridge = None
          Family = FitFamily.Gaussian
          Link = FitLink.Identity
          Control = defaultControl
          Output = FitOutput.Coefficients
          StdErrors = FitStdErrors.Classical }

    /// The response the estimation reads: `Cast(FloatType, Col response)`, the evaluator's own cast, so
    /// an int or a decimal response reaches the factorization exactly as a pipeline's `Cast` would hand
    /// it over, and a float response unchanged.
    let estimationResponse (spec: FitSpec) : ColExpr = Cast(FloatType, Col spec.Response)

    /// Every expression the spec carries, predictors in order and then the offset.
    let exprs (spec: FitSpec) : ColExpr list =
        (spec.Predictors |> List.map snd) @ Option.toList spec.Offset

    /// The spec with `f` applied to every expression it carries.
    let mapExprs (f: ColExpr -> ColExpr) (spec: FitSpec) : FitSpec =
        { spec with
            Predictors = spec.Predictors |> List.map (fun (n, e) -> n, f e)
            Offset = spec.Offset |> Option.map f }

    /// The params the spec's slots name: the ridge penalty, then the control's iteration bound and
    /// tolerance.
    let slotParams (spec: FitSpec) : string list =
        (spec.Ridge |> Option.map Slot.paramName |> Option.defaultValue [])
        @ Slot.paramName spec.Control.MaxIter
        @ Slot.paramName spec.Control.Tol

    /// The spec with every slot param bound in `env` replaced by its literal (a float slot takes a
    /// float cell, or an int cell read as its float; an int slot an int cell).
    let substituteSlots (env: Map<string, Cell>) (spec: FitSpec) : FitSpec =
        let bindFloat (s: Slot<float>) =
            match s with
            | Slot.Param n ->
                match Map.tryFind n env with
                | Some(Float v) -> Slot.Lit v
                | Some(Int v) -> Slot.Lit(float v)
                | _ -> s
            | Slot.Lit _ -> s

        { spec with
            Ridge = spec.Ridge |> Option.map bindFloat
            Control =
                { MaxIter = SlotBinding.bindInt env spec.Control.MaxIter
                  Tol = bindFloat spec.Control.Tol } }

/// The scale a `Predict` answers on (Phase 597).
[<RequireQualifiedAccess>]
type PredictScale =
    /// The linear predictor `η = Σ xⱼ·βⱼ + offset`.
    | Link
    /// The mean `μ = g⁻¹(η)` through the link's pinned inverse (`Glm.inverseLink`); its standard error
    /// by the delta method, `|dμ/dη| · se(η)`, and an interval's ends mapped through `g⁻¹` (Phase 600,
    /// D58 item 7).
    | Response

/// Which interval a `Predict` states about a row (Phase 597, `DECISIONS.md` D56).
[<RequireQualifiedAccess>]
type IntervalKind =
    /// For the mean at the row: `η ± q·se_fit`.
    | Confidence
    /// For one new observation at the row: `η ± q·se_pred`. The gaussian family's only.
    | Prediction

/// A `Predict` interval: its kind and its level, a two-sided coverage strictly between zero and one,
/// a `Slot` so a host can bind it. The quantile is `Fuaran.Compute.Distributions`' pinned
/// `StudentT.quantile` at the model's residual degrees of freedom, or `Normal.quantile` where the
/// family fixes its dispersion (Phase 618, `DECISIONS.md` D79), so any level is admissible.
type PredictInterval =
    { Kind: IntervalKind
      Level: Slot<float> }

/// Where a `Predict` reads its model (Phase 597).
[<RequireQualifiedAccess>]
type PredictModel =
    /// The training rows: the step fits its spec over this source — the factorization a `Fit` step
    /// over the same rows makes, bit for bit — and scores its input rows against every group's fit.
    /// The standard errors and the interval need this form: they read the fit's `R`.
    | Training of DataSource
    /// A table of `FitOutput.Coefficients`'s schema: the spec's group keys, `term` and `estimate`
    /// (other columns are not read). It carries neither `R` nor a categorical term's reference
    /// level, so it scores a point estimate over numeric terms only.
    | Coefficients of DataSource

/// Score rows against a fitted model (Phase 597, `DECISIONS.md` D56). The model's terms, intercept,
/// groups, weights, offset, ridge, family, link and control are the `Fit` spec's (its `Output` is not
/// read): a row is coded exactly as the fit coded its training rows, a categorical term against the
/// fit's own reference level, and its group's fit scores it.
type PredictSpec =
    {
        /// The model's spec, as a `Fit` step of it would carry it.
        Fit: FitSpec
        Model: PredictModel
        Scale: PredictScale
        /// The interval, if any: `lower` and `upper` columns appended after the standard errors.
        Interval: PredictInterval option
    }

/// Construction and derivations of a `PredictSpec` (Phase 597).
[<RequireQualifiedAccess>]
module PredictSpec =

    /// Score against `fit` refitted over the training rows `training`, on the response scale, with no
    /// interval.
    let ofTraining (fit: FitSpec) (training: DataSource) : PredictSpec =
        { Fit = fit
          Model = PredictModel.Training training
          Scale = PredictScale.Response
          Interval = None }

    /// The spec with `f` applied to every expression its model carries.
    let mapExprs (f: ColExpr -> ColExpr) (spec: PredictSpec) : PredictSpec =
        { spec with
            Fit = FitSpec.mapExprs f spec.Fit }

    /// The params the spec's slots name: the model's (`FitSpec.slotParams`), then the interval's
    /// level.
    let slotParams (spec: PredictSpec) : string list =
        FitSpec.slotParams spec.Fit
        @ (spec.Interval
           |> Option.map (fun i -> Slot.paramName i.Level)
           |> Option.defaultValue [])

    /// The spec with every slot param bound in `env` replaced by its literal.
    let substituteSlots (env: Map<string, Cell>) (spec: PredictSpec) : PredictSpec =
        let bindLevel (i: PredictInterval) =
            match i.Level with
            | Slot.Param n ->
                match Map.tryFind n env with
                | Some(Float v) -> { i with Level = Slot.Lit v }
                | _ -> i
            | Slot.Lit _ -> i

        { spec with
            Fit = FitSpec.substituteSlots env spec.Fit
            Interval = spec.Interval |> Option.map bindLevel }

/// One transform step — the full v1 verb set (spec §2). A pipeline is an ordered `Transform list`
/// over a `DataSource`.
type Transform =
    /// Keep rows whose predicate evaluates to `Bool true` (null / false drop).
    | Filter of ColExpr
    /// Keep/rename columns: ordered `(source, output)` pairs.
    | Project of (string * string) list
    /// A computed column `name` from a `ColExpr` (overwrites an existing column of the same name).
    | Derive of string * ColExpr
    /// Group by `keys`, producing one row per group with the listed aggregates.
    | GroupBy of string list * Agg list
    /// Join another source on `(leftCol, rightCol)` key pairs.
    | Join of DataSource * (string * string) list * JoinKind
    | Window of WindowSpec
    | Pivot of PivotSpec
    /// Long→wide's inverse: melt `valueVars` into `(variable, value)` rows, keeping `idVars`.
    | Unpivot of idVars: string list * valueVars: string list
    /// Order rows by the named keys. The COLUMN of each key is a `Slot` as of `0.23.0`, so a host
    /// can bind "sort by whichever column the user picked" without a parallel structure outside this
    /// type. The DIRECTION stays a literal: nothing asked for a bound direction, and a `Cell`-valued
    /// param would have to spell one as a string.
    | Sort of (Slot<string> * SortDir) list
    | Distinct
    /// Take `n` rows after skipping `offset`. Both are `Slot`s as of `0.23.0` — a page size and a
    /// page offset are the two slots a UI binds most often, and they were literals in this DU.
    | Limit of n: Slot<int> * offset: Slot<int>
    | Union of DataSource
    /// Phase 101 — keep the left rows whose FULL ROW also appears in `source`, preserving the left's
    /// order and its duplicate multiplicity (SQL `INTERSECT ALL`). Row identity is the same canonical
    /// token `Distinct` dedups on, so `Null` matches `Null` (unlike a `Join` key, where `cellEq`
    /// never matches a null) and an `Int 1` never matches a `Float 1.0`. Composes with `Distinct`
    /// exactly as `Union` does: `Intersect · Distinct` is SQL `INTERSECT`.
    | Intersect of DataSource
    /// Phase 101 — `Intersect`'s complement: keep the left rows whose full row does NOT appear in
    /// `source` (SQL `EXCEPT ALL`); `Except · Distinct` is SQL `EXCEPT`. The everyday "rows in A not
    /// in B" that had no spelling while `Union` shipped alone.
    | Except of DataSource
    /// Phase 596 (`DECISIONS.md` D48) — a named function, defined for the whole pipeline: every
    /// `ColExpr.Call` of its name, in any step and in any other definition's body, is expanded to
    /// its body before evaluation (`FnDef.expand`). The step itself changes no frame. Wire:
    /// `{"$type":"define","name":…,"params":[{"name":…,"default":<slot>?},…],"body":…}`.
    | Define of FnDef
    /// Phase 592 — fit a regression (plan §2.4, `DECISIONS.md` D53): one factorization per group by the
    /// streaming Givens QR of `Fuaran.Compute.Regression`, answering the table `FitOutput` names.
    /// Wire: `{"$type":"fit","response":…,"predictors":[{"name":…,"expr":…},…],"intercept":…,
    /// "groupBy":[…],"weights":…?,"offset":…?,"ridge":<slot>?,"family":…,"link":…,
    /// "control":{"maxIter":<slot>,"tol":<slot>},"output":…}`.
    | Fit of FitSpec
    /// Phase 597 — score the step's input rows against a fitted model (`DECISIONS.md` D56), appending
    /// `predicted` and, from training rows, `se_fit`, `se_pred` and an interval's `lower` and `upper`.
    /// Wire: `{"$type":"predict","fit":{<the fit step's members>},"model":{"from":"training"|
    /// "coefficients","source":…},"scale":"link"|"response","interval":{"kind":"confidence"|
    /// "prediction","level":<slot>}?}`.
    | Predict of PredictSpec
    /// Phase 621 — cluster the step's input rows (`DECISIONS.md` D76): k-means, one clustering per
    /// group, seeded from the pinned generator, answering the table `KMeansOutput` names. Wire:
    /// `{"$type":"kmeans","groupBy":[…],"features":[{"name":…,"expr":…},…],"standardise":…,
    /// "k":<slot>,"restarts":…,"maxIterations":…,"seed":<slot>,"silhouette":…,"output":…}`, a literal
    /// seed written as its decimal digits in a string.
    | KMeans of KMeansSpec
    /// Phase 621 — resample the step's input rows (D76): per group and replicate, a draw with
    /// replacement and the aggregates over it, answering the table `BootstrapOutput` names. Wire:
    /// `{"$type":"bootstrap","groupBy":[…],"cluster":…?,"replicates":<slot>,"seed":<slot>,
    /// "aggregates":[<agg>,…],"level":…?,"output":…}`.
    | Bootstrap of BootstrapSpec
    /// Phase 852 — reduce an ordered series to about `threshold` of its rows by Largest-Triangle-Three-
    /// Buckets (`D852.1`), every kept row whole and in input order. Wire: `{"$type":"lttb","x":…,"y":…,
    /// "threshold":<slot>,"withheld":…?}`.
    | Lttb of LttbSpec
    /// Phase 852 — reduce an ordered series to the first, least, greatest and last row of each of
    /// `buckets` equal spans of `x` (`D852.1`), every kept row whole and in input order. Wire:
    /// `{"$type":"envelopeBin","x":…,"y":…,"buckets":<slot>,"withheld":…?}`.
    | EnvelopeBin of EnvelopeBinSpec

// ---------------------------------------------------------------------------
//  Phase 269 — the planner's report vocabulary. The planner itself is `Plan` (Plan.fs), over the
//  engine `DataFrame.Planner` (DataFrame.fs); the types live here because the driver reads them.
// ---------------------------------------------------------------------------

/// One class of rewrite the planner performs (Phase 269). Three classes, and the rule that admits
/// each: FUSION changes which rows each step evaluates not at all and is always admissible;
/// PRUNING drops a column at the earliest step after its last read, never across a step that
/// reads the whole row, and changes no evaluation; REORDERING moves a `Filter` ahead of a step and
/// is admitted only where every evaluation the filter now removes from a row's path is provably
/// total — a `Filter` moved ahead of a `Derive` that could error on the dropped row would remove
/// an error the reference reports.
[<RequireQualifiedAccess>]
type RewriteClass =
    /// `Sort` then `Limit` run as one stable top-n over the pinned comparator with the arrival
    /// index as the tie-break — exactly `List.sortWith` then `List.truncate`, without sorting the
    /// rows the limit discards. The pipeline keeps both steps; the driver runs the pair as the
    /// kernel.
    | TopN
    /// A `Project` inserted where a column's last read is behind it, keeping the live columns in
    /// their order, so no step after it carries the dead column.
    | PruneColumns
    /// A `Filter` moved ahead of the `Sort` it followed.
    | FilterBeforeSort
    /// A `Filter` moved ahead of the `Derive` it followed.
    | FilterBeforeDerive

/// A rewrite the planner applied, at the 0-based index of the written pipeline's step it read.
type PlanRewrite =
    { Class: RewriteClass
      At: int
      Detail: string }

/// A rewrite the planner considered and declined, with the rule that declined it — for a host that
/// wants to know why its pipeline runs as written.
type PlanDeclined =
    { Class: RewriteClass
      At: int
      Reason: string }

/// What the planner did to a pipeline: the pipeline it read, the one it emits, and every rewrite
/// it applied or declined (Phase 269).
type PlanReport =
    { Written: Transform list
      Planned: Transform list
      Applied: PlanRewrite list
      Declined: PlanDeclined list }

/// Pure, total derivations over the `ColExpr` algebra (Phase 77) — the param surface a host reads to
/// derive dependency edges, reactivity subscriptions, and its unbound-param pruning policy. No
/// evaluation, no env: the edge is *computed from the expression*, never separately declared.
[<RequireQualifiedAccess>]
module ColExpr =

    /// Every `Param` name the expression references, in stable left-to-right order **with**
    /// duplicates (recursing through every sub-expression kind). `paramsOf` dedups; the raw walk is
    /// exposed for callers that want occurrence order preserved.
    let rec internal paramNames (e: ColExpr) : string list =
        match e with
        | Col _
        | Lit _
        // A `Now` carries no param name: the clock is a witness, not a binding.
        | Now _ -> []
        | Param n -> [ n ]
        | Binary(_, a, b) -> paramNames a @ paramNames b
        | Not x -> paramNames x
        | Coalesce xs -> xs |> List.collect paramNames
        | Case(cases, els) ->
            (cases |> List.collect (fun (w, t) -> paramNames w @ paramNames t))
            @ paramNames els
        | Cast(_, x) -> paramNames x
        | ApplyFn(_, xs) -> xs |> List.collect paramNames
        | InList(x, items) -> paramNames x @ (items |> List.collect paramNames)
        | IsNull x -> paramNames x
        // A list param shares the scalar params' namespace — reactivity/lease derivation needs it.
        | InParam(x, n) -> paramNames x @ [ n ]
        // A rounding's scale slot shares it too, as `Limit`'s does (Phase 277).
        | Quotient(a, b, r) -> paramNames a @ paramNames b @ Slot.paramName r.Scale
        | Rounded(x, r) -> paramNames x @ Slot.paramName r.Scale
        | Convert(x, _) -> paramNames x
        // Phase 596: a call's params are its arguments'; the definition's own are the `Define`'s.
        | Arg _ -> []
        | Call(_, args) -> args |> List.collect paramNames
        | Interpolate(x, _, _, _) -> paramNames x
        // Phase 744: a knot parameter is a list param, in the same namespace.
        | InterpolateParam(x, n, _, _) -> paramNames x @ [ n ]
        // Phase 756: bound, if to the wrong shape; the name is read no more.
        | InterpolateBound(x, _, _, _, _) -> paramNames x

    /// The distinct `Param` names an expression references, first-occurrence order, deduplicated.
    let paramsOf (e: ColExpr) : string list = paramNames e |> List.distinct

    /// A rounding's scale slot bound from `env` (Phase 277) — only to an `Int`, as `Limit`'s count
    /// slot binds: a cell of another shape is left as the param, so evaluation names the slot.
    let private bindScale (env: Map<string, Cell>) (r: Rounding) : Rounding =
        match r.Scale with
        | Slot.Param n ->
            match Map.tryFind n env with
            | Some(Int v) -> { r with Scale = Slot.Lit v }
            | _ -> r
        | Slot.Lit _ -> r


    /// Substitute every `Param n` bound in `env` with `Lit env.[n]` (leaving unbound params intact).
    /// The substitution witness `paramLaws` certifies against: `evalExpr` under `env` ≡ `evalExpr`
    /// over the substituted expression.
    let rec substitute (env: Map<string, Cell>) (e: ColExpr) : ColExpr =
        match e with
        | Col _
        | Lit _
        | Now _ -> e
        | Param n ->
            match Map.tryFind n env with
            | Some c -> Lit c
            | None -> e
        | Binary(op, a, b) -> Binary(op, substitute env a, substitute env b)
        | Not x -> Not(substitute env x)
        | Coalesce xs -> Coalesce(xs |> List.map (substitute env))
        | Case(cases, els) ->
            Case(cases |> List.map (fun (w, t) -> substitute env w, substitute env t), substitute env els)
        | Cast(ty, x) -> Cast(ty, substitute env x)
        | ApplyFn(fn, xs) -> ApplyFn(fn, xs |> List.map (substitute env))
        | InList(x, items) -> InList(substitute env x, items |> List.map (substitute env))
        | IsNull x -> IsNull(substitute env x)
        // Scalar substitution walks through but never binds a LIST param (that is
        // `substituteListParams`' job).
        | InParam(x, n) -> InParam(substitute env x, n)
        | Quotient(a, b, r) -> Quotient(substitute env a, substitute env b, bindScale env r)
        | Rounded(x, r) -> Rounded(substitute env x, bindScale env r)
        | Convert(x, u) -> Convert(substitute env x, u)
        | Arg _ -> e
        | Call(name, args) -> Call(name, args |> List.map (substitute env))
        | Interpolate(x, knots, kind, outside) -> Interpolate(substitute env x, knots, kind, outside)
        // A knot parameter is a LIST param: scalar substitution walks through and never binds it.
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(substitute env x, n, kind, outside)
        | InterpolateBound(x, n, v, kind, outside) -> InterpolateBound(substitute env x, n, v, kind, outside)

    /// A knot parameter's value read as knots (Phase 744, D744.1): the cells in order, two to a knot
    /// — `x0, y0, x1, y1, …` — each an `Int`, read as its float, or a `Float`. Any other value is no
    /// knot list, and `Error` says what it is instead (Phase 756): the first cell that is no number, by
    /// its position and its type, or else an odd count. Nothing else is checked here: the knot rule is
    /// `Interpolate`'s, applied when the step resolves.
    let internal knotsOfCells (cells: Cell list) : Result<(float * float) list, string> =
        let coordinate (c: Cell) =
            match c with
            | Int v -> Some(float v)
            | Float v -> Some v
            | _ -> None

        match cells |> List.tryFindIndex (coordinate >> Option.isNone) with
        | Some k ->
            let shape =
                match Cell.typeOf cells[k] with
                | Some t -> ColumnType.tag t
                | None -> "null"

            Error("a list whose cell " + string k + " is a " + shape + " cell")
        | None when List.length cells % 2 = 1 -> Error(string (List.length cells) + " cells, an odd count")
        | None ->
            cells
            |> List.choose coordinate
            |> List.chunkBySize 2
            |> List.map (fun pair -> pair[0], pair[1])
            |> Ok

    /// The refusal of a knot parameter bound to a value that is no knot list (Phase 756, D756.1) — a
    /// `TypeError` in the scalar slot's form, naming the parameter, the value's shape and the shape
    /// expected.
    let internal knotShapeRefusal (name: string) (shape: string) : string =
        "interpolate knots: param '"
        + name
        + "' is bound to "
        + shape
        + ", not a knot list (an even count of int or float cells: x0, y0, x1, y1, ...)"

    /// Substitute every `InParam(x, n)` bound in `listEnv` with `InList(x, <items as literals>)`,
    /// leaving unbound list params intact — the list-valued twin of `substitute` (Phase 91). A host
    /// binds a multi-select control's selection here; the "empty selection ⇒ no constraint" idiom
    /// is host-side policy (prune the step), exactly as for scalar params.
    ///
    /// The same seam binds a knot parameter (Phase 744, D744.1): `InterpolateParam(x, n, kind, outside)`
    /// bound to a knot list (`x0, y0, x1, y1, …`, each an `Int` or a `Float`) becomes
    /// `Interpolate(x, <those knots>, kind, outside)`, the literal form, whose knot rule the step
    /// applies when it resolves. A value of any other shape is bound as it stands, as
    /// `InterpolateBound(x, n, <the cells>, kind, outside)` (Phase 756, D756.1), so the step refuses it
    /// `TypeError` naming the parameter, as a scalar slot bound to the wrong shape is refused; a knot
    /// parameter `listEnv` does not bind is left, and evaluation refuses it `UnboundParam`.
    let rec substituteListParams (listEnv: Map<string, Cell list>) (e: ColExpr) : ColExpr =
        match e with
        | Col _
        | Lit _
        | Param _
        | Now _ -> e
        | InParam(x, n) ->
            let x = substituteListParams listEnv x

            match Map.tryFind n listEnv with
            | Some items -> InList(x, items |> List.map Lit)
            | None -> InParam(x, n)
        | Binary(op, a, b) -> Binary(op, substituteListParams listEnv a, substituteListParams listEnv b)
        | Not x -> Not(substituteListParams listEnv x)
        | Coalesce xs -> Coalesce(xs |> List.map (substituteListParams listEnv))
        | Case(cases, els) ->
            Case(
                cases
                |> List.map (fun (w, t) -> substituteListParams listEnv w, substituteListParams listEnv t),
                substituteListParams listEnv els
            )
        | Cast(ty, x) -> Cast(ty, substituteListParams listEnv x)
        | ApplyFn(fn, xs) -> ApplyFn(fn, xs |> List.map (substituteListParams listEnv))
        | InList(x, items) -> InList(substituteListParams listEnv x, items |> List.map (substituteListParams listEnv))
        | IsNull x -> IsNull(substituteListParams listEnv x)
        | Quotient(a, b, r) -> Quotient(substituteListParams listEnv a, substituteListParams listEnv b, r)
        | Rounded(x, r) -> Rounded(substituteListParams listEnv x, r)
        | Convert(x, u) -> Convert(substituteListParams listEnv x, u)
        | Arg _ -> e
        | Call(name, args) -> Call(name, args |> List.map (substituteListParams listEnv))
        | Interpolate(x, knots, kind, outside) -> Interpolate(substituteListParams listEnv x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) ->
            let x = substituteListParams listEnv x

            match Map.tryFind n listEnv with
            | Some cells ->
                match knotsOfCells cells with
                | Ok knots -> Interpolate(x, knots, kind, outside)
                | Error _ -> InterpolateBound(x, n, cells, kind, outside)
            | None -> InterpolateParam(x, n, kind, outside)
        | InterpolateBound(x, n, v, kind, outside) ->
            InterpolateBound(substituteListParams listEnv x, n, v, kind, outside)

    /// Replace every `Now g` with `Lit (clock g)` — the clock-pinning twin of `substitute`
    /// (Phase 125). A `Now` resolves this way and no other: Core holds no clock, so the reading is
    /// the caller's, taken once and frozen into the expression before anything evaluates.
    ///
    /// **Substitution rather than an evaluator argument, deliberately.** Threading a clock down
    /// `evalExpr` would give every call site a chance to supply a different one, and "the same
    /// pipeline twice under one clock agrees" would then be a claim about call-site discipline.
    /// Substituted, it is a claim about the expression: after this call the pipeline contains no
    /// `Now` at all, so what evaluates is a pure function of literals, and the determinism law
    /// (`Conformance.nowLaws`) is about the value rather than about who called what.
    ///
    /// The witness is read AT MOST ONCE PER GRAIN per call (`pinOnce`): two `Now NowGrain.Timestamp`
    /// nodes in one expression must be the same instant, or a pipeline could straddle a second and
    /// compare a row against two different "now"s.
    let rec substituteNow (clock: ClockWitness) (e: ColExpr) : ColExpr = substituteWithPinned (pinOnce clock) e

    /// One reading per grain, taken on first use. `Lazy` rather than a mutable dictionary:
    /// FSharp.Core only, Fable-clean, and a grain the expression never names is never asked for —
    /// a witness that reads a real clock, or charges for one, is not invoked for a grain nobody
    /// wanted.
    and internal pinOnce (clock: ClockWitness) : ClockWitness =
        let d = lazy (clock NowGrain.Date)
        let ts = lazy (clock NowGrain.Timestamp)

        fun g ->
            match g with
            | NowGrain.Date -> d.Value
            | NowGrain.Timestamp -> ts.Value

    /// The walk itself, over an ALREADY-pinned witness — so the pinning happens once at the entry
    /// point rather than once per recursive step.
    and internal substituteWithPinned (pinned: ClockWitness) (e: ColExpr) : ColExpr =
        let go = substituteWithPinned pinned

        match e with
        | Col _
        | Lit _
        | Param _ -> e
        | Now g -> Lit(pinned g)
        | Binary(op, a, b) -> Binary(op, go a, go b)
        | Not x -> Not(go x)
        | Coalesce xs -> Coalesce(xs |> List.map go)
        | Case(cases, els) -> Case(cases |> List.map (fun (w, t) -> go w, go t), go els)
        | Cast(ty, x) -> Cast(ty, go x)
        | ApplyFn(fn, xs) -> ApplyFn(fn, xs |> List.map go)
        | InList(x, items) -> InList(go x, items |> List.map go)
        | IsNull x -> IsNull(go x)
        | InParam(x, n) -> InParam(go x, n)
        | Quotient(a, b, r) -> Quotient(go a, go b, r)
        | Rounded(x, r) -> Rounded(go x, r)
        | Convert(x, u) -> Convert(go x, u)
        | Arg _ -> e
        | Call(name, args) -> Call(name, args |> List.map go)
        | Interpolate(x, knots, kind, outside) -> Interpolate(go x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(go x, n, kind, outside)
        | InterpolateBound(x, n, v, kind, outside) -> InterpolateBound(go x, n, v, kind, outside)

    /// Does the expression name `now` anywhere? The `paramsOf` analogue for the clock: a host that
    /// needs to know whether a pipeline is clock-dependent (to decide caching, or to refuse to
    /// evaluate one without pinning) reads it off the expression rather than declaring it beside.
    let rec usesNow (e: ColExpr) : bool =
        match e with
        | Now _ -> true
        | Col _
        | Lit _
        | Param _ -> false
        | Binary(_, a, b) -> usesNow a || usesNow b
        | Not x
        | Cast(_, x)
        | IsNull x
        | InParam(x, _) -> usesNow x
        | Coalesce xs
        | ApplyFn(_, xs) -> xs |> List.exists usesNow
        | Case(cases, els) -> (cases |> List.exists (fun (w, t) -> usesNow w || usesNow t)) || usesNow els
        | InList(x, items) -> usesNow x || (items |> List.exists usesNow)
        | Quotient(a, b, _) -> usesNow a || usesNow b
        | Rounded(x, _) -> usesNow x
        | Convert(x, _) -> usesNow x
        | Arg _ -> false
        | Call(_, args) -> args |> List.exists usesNow
        | Interpolate(x, _, _, _)
        | InterpolateParam(x, _, _, _)
        | InterpolateBound(x, _, _, _, _) -> usesNow x

/// Pure, total derivations over a `Transform` pipeline (Phase 77) — the load-bearing helper for a
/// host that wires a filter/state value into a declarative pipeline: `paramsOf` names every param the
/// pipeline depends on, so dependency edges + reactivity + unbound-param pruning are all *derived*.
[<RequireQualifiedAccess>]
module Transform =

    /// The step's verb, as a finding about it names it: the verb's canonical wire tag (`"groupBy"`,
    /// `"kmeans"`), the spelling the planner's report, the incremental seam's fall-back reasons and a
    /// consumer's own message all read, so none of them keeps a copy (Phase 739). Total over the closed
    /// `Transform`: a verb this file admits is named here or the package does not compile.
    let verbName (t: Transform) : string =
        match t with
        | Filter _ -> "filter"
        | Project _ -> "project"
        | Derive _ -> "derive"
        | GroupBy _ -> "groupBy"
        | Join _ -> "join"
        | Window _ -> "window"
        | Pivot _ -> "pivot"
        | Unpivot _ -> "unpivot"
        | Sort _ -> "sort"
        | Distinct -> "distinct"
        | Limit _ -> "limit"
        | Union _ -> "union"
        | Intersect _ -> "intersect"
        | Except _ -> "except"
        | Define _ -> "define"
        | Fit _ -> "fit"
        | Predict _ -> "predict"
        | KMeans _ -> "kmeans"
        | Bootstrap _ -> "bootstrap"
        | Lttb _ -> "lttb"
        | EnvelopeBin _ -> "envelopeBin"

    /// The tables a step reads besides its input, in the order the step names them (Phase 743,
    /// `D743.1`): a join's right source, a set operation's peer, a prediction's model (its training rows
    /// or its coefficient table); `[]` for a step that reads none. Every one is a source the evaluator
    /// resolves, so a consumer that admits only the sources a pipeline names reads them here. Total over
    /// the closed `Transform`: a verb this file admits is answered here or the package does not compile.
    let sourcesOf (t: Transform) : DataSource list =
        match t with
        | Join(source, _, _)
        | Union source
        | Intersect source
        | Except source -> [ source ]
        | Predict spec ->
            match spec.Model with
            | PredictModel.Training source
            | PredictModel.Coefficients source -> [ source ]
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

    /// The `Param` names a single step references (only `Filter` / `Derive` carry a `ColExpr`; every
    /// other verb contributes none). Occurrence order, with duplicates.
    let internal stepParamNames (t: Transform) : string list =
        match t with
        | Filter p -> ColExpr.paramNames p
        | Derive(_, e) -> ColExpr.paramNames e
        // `0.23.0` — a SLOT param shares the scalar params' namespace, so it is reported here and
        // nowhere else: a host's dependency edges, reactivity subscriptions and unbound-param
        // pruning all read `paramsOf`, and adding a second census for slots would mean each of them
        // had to learn about it.
        | Sort by -> by |> List.collect (fun (c, _) -> Slot.paramName c)
        | Limit(n, offset) -> Slot.paramName n @ Slot.paramName offset
        // Phase 596: a definition's defaults and the params its body reads — the params every call
        // of it may read once expanded.
        | Define fd ->
            (fd.Params
             |> List.collect (fun p -> p.Default |> Option.map Slot.paramName |> Option.defaultValue []))
            @ ColExpr.paramNames fd.Body
        // Phase 592: the terms' and the offset's params, then the slots' (`FitSpec.slotParams`).
        | Fit spec ->
            (FitSpec.exprs spec |> List.collect ColExpr.paramNames)
            @ FitSpec.slotParams spec
        // Phase 597: the model's, as its `Fit` would report them, then the interval's level.
        | Predict spec ->
            (FitSpec.exprs spec.Fit |> List.collect ColExpr.paramNames)
            @ PredictSpec.slotParams spec
        // Phase 621: the features' params, then the slots' (`k` and the seed; the replicates and the seed).
        | KMeans spec ->
            (KMeansSpec.exprs spec |> List.collect ColExpr.paramNames)
            @ KMeansSpec.slotParams spec
        | Bootstrap spec -> BootstrapSpec.slotParams spec
        // Phase 852: the threshold's, the bucket count's.
        | Lttb spec -> LttbSpec.slotParams spec
        | EnvelopeBin spec -> EnvelopeBinSpec.slotParams spec
        | Project _
        | GroupBy _
        | Join _
        | Window _
        | Pivot _
        | Unpivot _
        | Distinct
        | Union _
        | Intersect _
        | Except _ -> []

    /// Every distinct `Param` name a pipeline references, in first-occurrence order across the steps,
    /// deduplicated. Total over every step kind (incl. `Join` / `Window` / `Pivot`, which carry no
    /// param sub-expressions today and so contribute nothing).
    let paramsOf (pipeline: Transform list) : string list =
        pipeline |> List.collect stepParamNames |> List.distinct

    /// Substitute every param bound in `env` through the whole pipeline — each step's `ColExpr`,
    /// and (`0.23.0`) each step's scalar `Slot`s.
    ///
    /// A slot param binds only when the bound cell has the slot's shape: an `Int` at a count slot,
    /// a `Str` at a column slot. A cell of the wrong shape is LEFT UNSUBSTITUTED rather than
    /// coerced, so the defect surfaces at evaluation as a `TypeError` naming the slot, where a
    /// coercion here would have silently sorted by the string "3".
    let substitute (env: Map<string, Cell>) (pipeline: Transform list) : Transform list =
        let bindInt (s: Slot<int>) =
            match s with
            | Slot.Param n ->
                match Map.tryFind n env with
                | Some(Int v) -> Slot.Lit v
                | _ -> s
            | _ -> s

        let bindStr (s: Slot<string>) =
            match s with
            | Slot.Param n ->
                match Map.tryFind n env with
                | Some(Str v) -> Slot.Lit v
                | _ -> s
            | _ -> s

        pipeline
        |> List.map (fun t ->
            match t with
            | Filter p -> Filter(ColExpr.substitute env p)
            | Derive(n, e) -> Derive(n, ColExpr.substitute env e)
            | Sort by -> Sort(by |> List.map (fun (c, d) -> bindStr c, d))
            | Limit(n, offset) -> Limit(bindInt n, bindInt offset)
            // Phase 596: a default param binds to any cell, as an expression `Param` does.
            | Define fd ->
                let bindCell (p: FnParam) =
                    match p.Default with
                    | Some(Slot.Param n) ->
                        match Map.tryFind n env with
                        | Some c -> { p with Default = Some(Slot.Lit c) }
                        | None -> p
                    | _ -> p

                Define
                    { fd with
                        Params = fd.Params |> List.map bindCell
                        Body = ColExpr.substitute env fd.Body }
            | Fit spec -> Fit(spec |> FitSpec.mapExprs (ColExpr.substitute env) |> FitSpec.substituteSlots env)
            | Predict spec ->
                Predict(
                    spec
                    |> PredictSpec.mapExprs (ColExpr.substitute env)
                    |> PredictSpec.substituteSlots env
                )
            | KMeans spec ->
                KMeans(
                    spec
                    |> KMeansSpec.mapExprs (ColExpr.substitute env)
                    |> KMeansSpec.substituteSlots env
                )
            | Bootstrap spec -> Bootstrap(BootstrapSpec.substituteSlots env spec)
            | Lttb spec -> Lttb(LttbSpec.substituteSlots env spec)
            | EnvelopeBin spec -> EnvelopeBin(EnvelopeBinSpec.substituteSlots env spec)
            | other -> other)

    /// Substitute every LIST param bound in `listEnv` through the whole pipeline (Phase 91) —
    /// the list-valued twin of `substitute`.
    let substituteListParams (listEnv: Map<string, Cell list>) (pipeline: Transform list) : Transform list =
        pipeline
        |> List.map (fun t ->
            match t with
            | Filter p -> Filter(ColExpr.substituteListParams listEnv p)
            | Derive(n, e) -> Derive(n, ColExpr.substituteListParams listEnv e)
            | Define fd ->
                Define
                    { fd with
                        Body = ColExpr.substituteListParams listEnv fd.Body }
            | Fit spec -> Fit(FitSpec.mapExprs (ColExpr.substituteListParams listEnv) spec)
            | Predict spec -> Predict(PredictSpec.mapExprs (ColExpr.substituteListParams listEnv) spec)
            | KMeans spec -> KMeans(KMeansSpec.mapExprs (ColExpr.substituteListParams listEnv) spec)
            | other -> other)

    /// Pin the clock through the whole pipeline (Phase 125): every `ColExpr.Now` becomes the
    /// literal `clock` returns for its grain. ONE reading per grain per call is what makes a
    /// pipeline's two `Now`s agree with each other — a witness that returned a fresh reading per
    /// call would let `Derive("a", Now g)` and `Derive("b", Now g)` disagree within one evaluation,
    /// which is the defect a host threading a param by hand was already avoiding by accident.
    let substituteNow (clock: ClockWitness) (pipeline: Transform list) : Transform list =
        let pinned = ColExpr.pinOnce clock

        pipeline
        |> List.map (fun t ->
            match t with
            | Filter p -> Filter(ColExpr.substituteWithPinned pinned p)
            | Derive(n, e) -> Derive(n, ColExpr.substituteWithPinned pinned e)
            | Define fd ->
                Define
                    { fd with
                        Body = ColExpr.substituteWithPinned pinned fd.Body }
            | Fit spec -> Fit(FitSpec.mapExprs (ColExpr.substituteWithPinned pinned) spec)
            | Predict spec -> Predict(PredictSpec.mapExprs (ColExpr.substituteWithPinned pinned) spec)
            | KMeans spec -> KMeans(KMeansSpec.mapExprs (ColExpr.substituteWithPinned pinned) spec)
            | other -> other)

    /// The literal `Limit` — `Transform.limit 10 0` for the common case, so a call site that never
    /// binds a param reads as it did before `0.23.0`.
    let limit (n: int) (offset: int) : Transform = Limit(Slot.Lit n, Slot.Lit offset)

    /// The literal `Sort` — `Transform.sortBy [ "total", Desc ]`, the pre-`0.23.0` spelling.
    let sortBy (by: (string * SortDir) list) : Transform =
        Sort(by |> List.map (fun (c, d) -> Slot.Lit c, d))

    /// Every SLOT param the pipeline still carries unresolved, first-occurrence order, deduplicated
    /// (`0.23.0`). A subset of `paramsOf`, and the half a STATIC reader has to know about: a slot
    /// param means the step's shape — which column it orders by, how many rows it keeps — is not
    /// known without an env, so a static walk over the pipeline cannot answer for it.
    let slotParamsOf (pipeline: Transform list) : string list =
        pipeline
        |> List.collect (fun t ->
            match t with
            | Sort by -> by |> List.collect (fun (c, _) -> Slot.paramName c)
            | Limit(n, offset) -> Slot.paramName n @ Slot.paramName offset
            | Fit spec -> FitSpec.slotParams spec
            | Predict spec -> PredictSpec.slotParams spec
            | KMeans spec -> KMeansSpec.slotParams spec
            | Bootstrap spec -> BootstrapSpec.slotParams spec
            | Lttb spec -> LttbSpec.slotParams spec
            | EnvelopeBin spec -> EnvelopeBinSpec.slotParams spec
            | _ -> [])
        |> List.distinct

    /// Does the pipeline name `now` anywhere? The clock's `paramsOf` — a host reads clock
    /// dependence off the pipeline rather than declaring it beside.
    let usesNow (pipeline: Transform list) : bool =
        pipeline
        |> List.exists (fun t ->
            match t with
            | Filter p -> ColExpr.usesNow p
            | Derive(_, e) -> ColExpr.usesNow e
            | Define fd -> ColExpr.usesNow fd.Body
            | Fit spec -> FitSpec.exprs spec |> List.exists ColExpr.usesNow
            | Predict spec -> FitSpec.exprs spec.Fit |> List.exists ColExpr.usesNow
            | KMeans spec -> KMeansSpec.exprs spec |> List.exists ColExpr.usesNow
            | _ -> false)
