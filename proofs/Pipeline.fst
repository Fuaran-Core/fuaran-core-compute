(*
   Pipeline — the counted transform-pipeline driver AND the expression evaluator it charges for:
   `Fuaran.Compute.DataFrame`'s closed `ColExpr` and `Transform` algebra, the private `evalExpr` with
   its four inner loops, `evalFilter`, `evalDerive`, `evalStep`'s dispatch, and
   `evalPipelineWithInEnvCounted`'s fold with its cost model, modelled clause for clause and proved
   total, budget-monotone and work-bounded (fuaran-core Phase 154; the evaluator made concrete by
   Phase 234).

   WHAT IS MODELLED. `src/Fuaran.Compute.DataFrame/DataFrame.fs`, the evaluator, with the vocabulary
   it closes over from `Algebra.fs` and `EvalError` from `EvalSupport.fs` beside it (one file until
   Phase 736):

     - the two closed DUs, `ColExpr` (thirteen cases) and `Transform` (fourteen verbs), with every
       payload type they carry (`Cell`, `ColumnType`, `BinOp`, `ScalarFn`, `AggFn`, `WindowFn`,
       `JoinKind`, `SortDir`, `NowGrain`, `Slot`, `Agg`, `WindowSpec`, `PivotSpec`, `DataSource`)
       and the `EvalError` DU — restated in full so that a clause over a VERB (`costOf`), a walk
       over an EXPRESSION (`expr_nodes`) and the evaluator's own arms are total over the same
       alphabet the F# compiler closes;
     - the evaluator's working form `Frame` (a schema and row-major rows — `toFrame` / `ofFrame`
       are the transpose each way, so the model carries the row-major form only and a `Table`
       IS a frame here), with the well-formedness `toFrame` establishes (every row as wide as
       the schema) carried as a refinement, because it is what `List.item i row` needs;
     - the private `evalExpr env cols row e`, every one of its fifteen arms and its four inner
       loops (`Coalesce`'s `go`, `Case`'s `go`, `InList`'s `go sawNull`, `ApplyFn`'s `evalArgs`),
       in the order production evaluates and with every short circuit production takes;
     - `evalFilter` and `evalDerive` (with the derived column's typing — `derivedTypingIn` over the
       static typer and, where that leaves the column to the cells, over the env-substituted
       expression (Phase 413), `typeFromCells`' widening join and its float-beside-decimal refusal, Phase
       338 — `colIndex` and the replace-or-append of a derived column) — the two verbs that reach
       `evalExpr`, and the only two;
     - `evalStep`'s dispatch: `Filter` and `Derive` to the two above, every other verb to its
       primitive;
     - `evalPipelineWithInEnvCounted`: its local `costOf` — a `Filter` or a `Derive` is charged
       the frame's row count where it stands, every other verb is charged nothing — and its loop
       `go`, which folds the steps threading the frame and the count; and
     - `evalPipelineWithInEnv`, which is `evalPipelineWithInEnvCounted … |> Result.map fst` and
       nothing else.

   TWO things are PARAMETERS rather than clauses, and each is an ASSUMPTION the theorems below
   are conditional on exactly as far as this header says and no further:

     - THE CELL PRIMITIVES (`prims`): the four operator-class primitives `evalExpr`'s `Binary`
       arm dispatches to (`arith` / `comparison` / `logical` / `stringPred`, taken as ONE function
       of the operator, which is what the arm's `match op with …` makes of them), `castCell`,
       `applyScalar`, `compareCells`, and (Phase 277) `quotientCell` and `roundedCell`, the one
       rounding kernel over cells. They are the arithmetic, the coercions and the pinned
       float layout, and no theorem here reads a cell they produce: `eval_expr` threads their
       outcome and nothing else. What is ASSUMED of them is only what their TYPE says — each is a
       total function of its arguments that returns a cell or a named error — and, because a
       function of cells cannot call `evalExpr`, that none of them evaluates an expression. Every
       theorem holds for every such record; the differential instantiates it at production's own
       primitives, each read through the public `evalExprInRow` on a one-node expression.
     - THE OTHER TWELVE VERBS (`other_fn`): `Project`, `GroupBy`, `Join`, `Window`, `Pivot`,
       `Unpivot`, `Sort`, `Distinct`, `Limit`, `Union`, `Intersect`, `Except` — group aggregation,
       windows, pivots, joins, the set operations — with the resolver and the param env closed
       over, as the F# closure closes over them. What is ASSUMED of them is, again, their type:
       on a well-formed frame each returns a well-formed frame or a named error (`toFrame`
       produces one by construction and `ofFrame` throws on anything else), and each evaluates
       NO expression — which is a fact about the source (`evalStep`'s twelve other arms carry no
       `ColExpr` and reach neither `evalExpr` nor `evalExprInRow`), and is what `costOf` charging
       them nothing already asserts. `work` below charges them no expression work for that reason.
       SINCE PHASE 434 the parameter is NARROWED, not here but in `Relational.fst`, which opens
       this module: each of the twelve verbs' output schema and every refusal that reads the
       schema or the pipeline text is a clause there (`step_schema`), and `Relational.other_of`
       builds an `other_fn` from those clauses and a row function — so what is assumed of the
       twelve is their ROWS, and the schema-level assumption this paragraph records is discharged
       by construction for every `other_fn` built that way.

   Everything else — the expression evaluator, the filter, the derive, the dispatch, the driver,
   the cost model, the two entry points — is a clause, and the theorems about EXPRESSION WORK are
   proved over the clauses, not assumed of a host.

   WHAT IS PROVED, over any cell primitives, any twelve-verb evaluator, any param environment, any
   pipeline and any well-formed input frame:

     - `eval_total` — the counted evaluator returns `Ok` exactly when every step succeeded along
       the walk, and then the count is the walk's cost; otherwise it returns the FIRST failing
       step's own error, verbatim. The driver invents no refusal: there is no case in `go` that
       produces an `Error` a step did not. Termination is structural on the pipeline, and inside
       a step structural on the expression and on the rows, all checked by the prover; the one
       partial operation on the modelled path — `List.item i row` in the `Col` arm — is in range
       on a well-formed frame by refinement, and so are `evalDerive`'s `List.map2` lengths.
       `over_limit_not_refused` is the corollary that names the finding below.
     - `budget_monotone` — the count is monotone in the pipeline PREFIX: if `p ++ q` evaluates to
       `Ok (_, m')` then `p` evaluates to `Ok (_, m)` with `m <= m'` (`go_app` is the split —
       the fold over a concatenation is the fold over the prefix continued over the suffix from
       the prefix's frame and count — and `go_count_ge` that a count never goes down).
     - `visits_le_nodes` — ONE row's evaluation of an expression makes at most as many `evalExpr`
       invocations as the expression has nodes. `expr_visits` counts the invocations `eval_expr`
       makes on that row, itself included, following every short circuit exactly as the
       evaluator takes it (a `Binary` whose left operand fails never evaluates its right; a
       `Coalesce` stops at the first non-null; a `Case` stops at the first true `when` and reads
       its `else` only when none was; an `InList` stops at the first match, and reads no item
       when its subject is null; an `ApplyFn` stops at the first failing argument). The lemma is
       a mutual induction over the expression and its three list walks, and it is what "the
       evaluator is structural and visits a node at most once" MEANS, proved rather than said.
     - `rows_visits_le` — over a step's rows, the invocations the step makes (stopping at the
       first row that fails, as `evalFilter` and `evalDerive` do) are at most rows times nodes.
     - `work_bounded` — the §21.8 expression-node limit, taken as a HYPOTHESIS on the pipeline
       (`within_limit`: every expression a `Filter` or a `Derive` carries has at most
       `Limits.max_expr_nodes` nodes), bounds the expression work the count stands for: the
       `evalExpr` invocations the walk makes (`work` — the visits at each charged step, read off
       the concrete evaluator through `rows_visits`) are at most the count times the limit. This
       is what the count MEANS under the format's bound. For the two expression-evaluating steps
       it is UNCONDITIONAL on any parameter: `work` is computed by the modelled evaluator and the
       bound is proved of it. For the twelve other steps it rests on the assumption named above —
       that they evaluate no expression — which is the same assumption `costOf` makes in charging
       them nothing, and the only place a parameter enters this theorem.
     - `uncounted_is_projection` — `evalPipelineWithInEnv` is `evalPipelineWithInEnvCounted`
       projected on its first component. It is the one-line identity the source is, and it
       replaces the `counted_agrees` the phase was chartered with: there is no second path for
       the counted one to agree with.

   THE FINDING, read off the tree and carried as a theorem so that it goes red if the tree moves:
   `Limits.max_expr_nodes` (§21.8, 512) is ENFORCED NOWHERE under `src/`. `over_limit_not_refused`
   says a pipeline outside the limit whose every step succeeds evaluates to `Ok` — the driver has
   no clause that reads the bound — and the differential asserts the same on the shipped evaluator
   with a 513-node expression. Whether a conformant host must refuse such a pipeline is §21.2's
   question for a later operator decision; this phase records it and changes nothing, because
   adding the refusal would breach its own zero-impact constraint.

   WHAT IS NOT CLAIMED. Anything about a cell primitive beyond its type: what `Add` does to two
   floats, what `Cast` accepts, when `compareCells` says `None` — those are the laws'
   (`Conformance.transformLaws`) and the differential's, never a theorem here. Anything about the
   twelve verbs' semantics: what a `GroupBy` emits, what a `Join` fans out to. Anything about
   `toFrame` / `ofFrame` beyond their being the transpose (the model holds one form). That the
   count is bounded by the INPUT's row count: a `Join` or a `Union` can grow a frame, and the
   count is charged where the step stands, which is what monotone-in-the-prefix says and what a
   bound in the input would not. The `…At` entry points (`substituteNow` then this driver) and
   the codec.

   HOW TO READ IT. Every definition names its F# counterpart. The module opens `Limits` for the
   one constant it takes as a premise, and nothing else; it restates `outcome` and the list
   helpers it needs, and extracts beside the other models sharing only `Prims.fs` and the
   `option` shim. Every type parameter is `Type0` — a bare `Type` is universe-polymorphic, and
   Phase 154's trial measured the universe terms keeping a seven-parameter draft from finishing
   in 720s where `Type0` finished in seconds; an F# type parameter is `Type0` anyway.

   Apache-2.0, like everything beside it.
*)
module Pipeline

open Limits

(* ======================================================================================
   0. The helpers, self-contained, each naming the FSharp.Core function it stands for.
   ====================================================================================== *)

(* F#: `Result<'a, 'e>`. *)
type outcome (a e:Type0) =
  | Ok    : a -> outcome a e
  | Error : e -> outcome a e

(* F#: `Result.map`. *)
let result_map (#a #b #e:Type0) (f:a -> b) (r:outcome a e) : Tot (outcome b e) =
  match r with
  | Ok x -> Ok (f x)
  | Error err -> Error err

(* F#: `Result.bind`. *)
let result_bind (#a #b #e:Type0) (r:outcome a e) (f:a -> outcome b e) : Tot (outcome b e) =
  match r with
  | Ok x -> f x
  | Error err -> Error err

(* F#: `List.length`. *)
let rec len (#a:Type0) (l:list a) : Tot nat =
  match l with
  | [] -> 0
  | _ :: t -> 1 + len t

(* F#: `@`. *)
let rec app (#a:Type0) (l m:list a) : Tot (list a) =
  match l with
  | [] -> m
  | h :: t -> h :: app t m

(* F#: `List.item i l`, at an index the caller has proved in range — production's `List.item`
   throws past the end, so the refinement is exactly the obligation the model has to discharge,
   and the `Col` arm below discharges it from the frame's well-formedness. *)
let rec nth (#a:Type0) (l:list a) (i:nat{i < len l}) : Tot a (decreases l) =
  match l with
  | x :: t -> if i = 0 then x else nth t (i - 1)

(* F#: `l |> List.mapi (fun j x -> if j = i then v else x)` — `evalDerive`'s in-place replace. *)
let rec set_at (#a:Type0) (i:nat) (v:a) (l:list a) : Tot (list a) (decreases l) =
  match l with
  | [] -> []
  | x :: t -> if i = 0 then v :: t else x :: set_at (i - 1) v t

(* F#: `cols |> List.map fst` — the private `available`, and `env |> Map.toList |> List.map fst`. *)
let rec names (#b:Type0) (l:list (string & b)) : Tot (list string) =
  match l with
  | [] -> []
  | (n, _) :: t -> n :: names t

(* F#: `Map.tryFind name env`, over the map as the association list `Map.toList` renders it —
   the standing sets-and-maps-are-lists bridge. *)
let rec assoc (#b:Type0) (name:string) (l:list (string & b)) : Tot (option b) =
  match l with
  | [] -> None
  | (n, v) :: t -> if n = name then Some v else assoc name t

(* F#: `cols |> List.tryFindIndex (fun (n, _) -> n = name)` — the private `colIndex`. The
   refinement carries the fact every caller needs: a found index is inside the schema. *)
let rec index_of (#b:Type0) (name:string) (l:list (string & b))
  : Tot (o:option nat{match o with Some i -> i < len l | None -> True}) =
  match l with
  | [] -> None
  | (n, _) :: t ->
    if n = name then Some 0
    else (match index_of name t with Some i -> Some (i + 1) | None -> None)

let rec len_app (#a:Type0) (l m:list a) : Lemma (ensures len (app l m) == len l + len m) =
  match l with
  | [] -> ()
  | _ :: t -> len_app t m

let rec len_set_at (#a:Type0) (i:nat) (v:a) (l:list a)
  : Lemma (ensures len (set_at i v l) == len l) (decreases l) =
  match l with
  | [] -> ()
  | _ :: t -> if i = 0 then () else len_set_at (i - 1) v t

(* ======================================================================================
   1. The vocabulary — every closed type a `ColExpr` or a `Transform` carries, restated so the
      algebras below are total over the alphabet the F# compiler closes. `Column.fs` owns
      `Cell` / `ColumnType` / `AggFn` / `DataSource`; `Algebra.fs` the rest; `EvalSupport.fs` `EvalError`.
   ====================================================================================== *)

(* F#: `ColumnType`. *)
type column_type =
  | IntType
  | FloatType
  | BoolType
  | StringType
  | DateType
  | TimestampType
  (* Phase 277: the exact decimal (Core `0.33.0`). *)
  | DecimalType

(* F#: `Cell`. A float crosses as an opaque carrier (its round-trip `R` text), as in `Query.fst`:
   the evaluator's arms read a cell only for `Bool` and `Null` (the two `Not` reads, the `Filter`
   keep, the `Coalesce` / `InList` / `IsNull` null tests), every other read is a primitive's. *)
type cell =
  | Int       : int -> cell
  | Float     : string -> cell
  | Bool      : bool -> cell
  | Str       : string -> cell
  | Date      : string -> cell
  | Timestamp : string -> cell
  | Null      : cell
  (* Phase 277: canonical decimal text, an opaque carrier like a float's — every read of it is a
     primitive's. Declared after `Null`, as the F# case is. *)
  | Decimal   : string -> cell

(* F#: `JoinKind`. *)
type join_kind =
  | Inner
  | Left
  | Right
  | Outer
  | Semi
  | Anti

(* F#: `WindowFn`. `NTile` carries its bucket count. *)
type window_fn =
  | RowNumber
  | Rank
  | Lag
  | Lead
  | CumulSum
  | RollingMean
  | DenseRank
  | CompetitionRank
  | NTile : int -> window_fn
  | CumulMax
  | CumulMin
  | RollingSum

(* F#: `SortDir`. *)
type sort_dir =
  | Asc
  | Desc

(* F#: `ScalarFn`. *)
type scalar_fn =
  | Abs
  | Round
  | Floor
  | Ceil
  | Length
  | Lower
  | Upper
  | Substr
  | DatePart
  | Concat
  | Trim
  | Replace
  | DateDiffDays
  | Sqrt
  | Least
  | Greatest
  | IndexOf
  (* Phase 557 (D43): the power functions; section 14 models what each computes. *)
  | Pow
  | Exp
  | Ln
  | Log10

(* F#: `BinOp`. *)
type bin_op =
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
  | Contains
  | StartsWith
  | EndsWith

(* F#: `NowGrain.Date` / `NowGrain.Timestamp` — prefixed here because `Date` and `Timestamp` are
   `cell` constructors in the same namespace (the F# type is `RequireQualifiedAccess` for exactly
   that collision). *)
type now_grain =
  | GrainDate
  | GrainTimestamp

(* F#: `AggFn`. *)
type agg_fn =
  | Sum
  | Mean
  | Min
  | Max
  | Count
  | Median
  | StdDev
  | First
  | Last
  | CountDistinct

(* F#: `Slot<'T>` — `Slot.Lit` / `Slot.Param`, prefixed for the same reason as `now_grain`. *)
type slot (a:Type0) =
  | SlotLit   : a -> slot a
  | SlotParam : string -> slot a

(* F#: `RoundingMode` (Phase 277). Prefixed because `Floor` is already a `scalar_fn` constructor
   here, as `NowGrain`'s cases are prefixed beside `cell`'s. *)
type rounding_mode =
  | RoundHalfEven
  | RoundHalfUp
  | RoundHalfDown
  | RoundUp
  | RoundDown
  | RoundCeiling
  | RoundFloor

(* F#: `Rounding` — `{ Scale; Mode }`. *)
type rounding = { r_scale : slot int; r_mode : rounding_mode }

(* F#: `Schema`. *)
type schema = list (string & column_type)

(* F#: the evaluator's private `Frame` — `{ Cols: Schema; Rows: Cell list list }` — and, through
   `toFrame` / `ofFrame` (the transpose each way, Phase 206), the `Table` it is a view of. *)
type frame = { cols : schema; rows : list (list cell) }

(* F#: `DataSource`. An embedded table crosses as its row-major view. *)
type data_source =
  | Embedded : frame -> data_source
  | Ref      : string -> data_source

(* F#: `ColExpr`, all sixteen cases. `Convert` carries its target unit as the unit's canonical
   TEXT (`Unit.render`; Phase 429, section 13): one product is one text, so text equality is unit
   equality, and the algebra the check composes units through is a parameter of the check. *)
type col_expr =
  | Col      : string -> col_expr
  | Lit      : cell -> col_expr
  | Param    : string -> col_expr
  | Binary   : bin_op -> col_expr -> col_expr -> col_expr
  | Not      : col_expr -> col_expr
  | Coalesce : list col_expr -> col_expr
  | Case     : list (col_expr & col_expr) -> col_expr -> col_expr
  | Cast     : column_type -> col_expr -> col_expr
  | ApplyFn  : scalar_fn -> list col_expr -> col_expr
  | InList   : col_expr -> list col_expr -> col_expr
  | IsNull   : col_expr -> col_expr
  | InParam  : col_expr -> string -> col_expr
  | Now      : now_grain -> col_expr
  | Quotient : col_expr -> col_expr -> rounding -> col_expr
  | Rounded  : col_expr -> rounding -> col_expr
  | Convert  : col_expr -> string -> col_expr

(* F#: `Agg` — `{ Name; Fn; Of }`. *)
type agg = { a_name : string; a_fn : agg_fn; a_of : string }

(* F#: `WindowSpec` — `{ PartitionBy; OrderBy; Fn; Of; As }`. *)
type window_spec =
  { partition_by : list string;
    order_by     : list (string & sort_dir);
    w_fn         : window_fn;
    w_of         : string;
    w_as         : string }

(* F#: `PivotSpec` — `{ Index; On; Values; Agg }`. *)
type pivot_spec = { p_index : list string; p_on : string; p_values : string; p_agg : agg_fn }

(* F#: `Transform`, all fourteen verbs, in the DU's order. *)
type transform =
  | Filter    : col_expr -> transform
  | Project   : list (string & string) -> transform
  | Derive    : string -> col_expr -> transform
  | GroupBy   : list string -> list agg -> transform
  | Join      : data_source -> list (string & string) -> join_kind -> transform
  | Window    : window_spec -> transform
  | Pivot     : pivot_spec -> transform
  | Unpivot   : list string -> list string -> transform
  | Sort      : list (slot string & sort_dir) -> transform
  | Distinct  : transform
  | Limit     : slot int -> slot int -> transform
  | Union     : data_source -> transform
  | Intersect : data_source -> transform
  | Except    : data_source -> transform

(* F#: `EvalError`, all ten cases, in the DU's order. The evaluator's own arms raise four of them
   (`UnknownColumn`, `TypeError`, `UnboundParam`, `UnpinnedClock`); the unit check of section 13
   raises `UnitMismatch` (Phase 429) before any row; the rest are the primitives' and the twelve
   verbs' to raise, and the driver threads whichever it is handed. *)
type eval_error =
  | UnknownColumn    : string -> list string -> eval_error
  | TypeError        : string -> eval_error
  | AggError         : string -> eval_error
  | JoinError        : string -> eval_error
  | ArityError       : string -> int -> int -> eval_error
  | UnresolvedSource : string -> eval_error
  | OverflowError    : string -> eval_error
  | UnboundParam     : string -> list string -> eval_error
  | UnpinnedClock    : now_grain -> eval_error
  | UnitMismatch     : string -> col_expr -> string -> string -> eval_error

(* F#: `Map<string, Cell>` — the param environment, as the association list `Map.toList` renders
   it (sorted by key, keys distinct), which is exactly what `Map.tryFind` and the `UnboundParam`
   listing read of it. *)
type param_env = list (string & cell)

(* ======================================================================================
   2. The cost model — `costOf`, local to `evalPipelineWithInEnvCounted`:

        let costOf (f: Frame) (step: Transform) =
            match step with
            | Filter _
            | Derive _ -> List.length f.Rows
            | _ -> 0

      "The unit is one evaluation of one step's expression against one row … A `Filter` and a
      `Derive` evaluate their expression once per row alive at that step, so each is charged the
      frame's row count where it stands; every other verb evaluates no per-row expression and is
      charged none."
   ====================================================================================== *)

(* F#: `costOf`. *)
let cost_of (f:frame) (step:transform) : Tot nat =
  match step with
  | Filter _ -> len f.rows
  | Derive _ _ -> len f.rows
  | _ -> 0

(* ======================================================================================
   3. The cell primitives the host supplies, and `evalExpr` clause for clause.
   ====================================================================================== *)

(* THE FIRST PARAMETER. The primitives `evalExpr` calls on cells, each naming its F# source. A
   record of functions rather than six parameters, so that the differential hands the model
   production's own in one value. *)
noeq type prims = {
  (* `Binary`'s dispatch — `arith` / `comparison` / `logical` / `stringPred` by operator class,
     as the arm's `match op with …` glues them. *)
  binary    : bin_op -> cell -> cell -> outcome cell eval_error;
  (* `castCell`. *)
  cast_cell : column_type -> cell -> outcome cell eval_error;
  (* `applyScalar`. *)
  apply_fn  : scalar_fn -> list cell -> outcome cell eval_error;
  (* `compareCells` — `InList`'s membership test reads `Some 0` / `Some _` / `None` of it. *)
  compare   : cell -> cell -> option int;
  (* `quotientCell` (Phase 277) — the mode, the resolved scale, the two operands. *)
  quotient  : rounding_mode -> int -> cell -> cell -> outcome cell eval_error;
  (* `roundedCell` (Phase 277). *)
  rounded   : rounding_mode -> int -> cell -> outcome cell eval_error;
  (* Phase 470 (D38) — what `Vec.packAt` writes for an int in a float or a decimal column (Core
     `1.0.0`, Phase 423): the float carrier of `float v`, and `string v`. The two `Frame.fst`'s host
     carries under the same names, so the differential instantiates both models from one production
     function. (`ScaledDecimal.scaleOf` was a third until Phase 472: the packing no longer decides a
     verdict over the column, so it consults no scale.) *)
  float_of_int : int -> string;
  int_text     : int -> string;
}

(* F#: `resolveScale` (Phase 277) — a rounding's scale against the env. A literal is itself; a
   param reads the env, unbound is `UnboundParam` and a cell that is not an int a `TypeError`
   naming the rounding scale. The range is the primitive's check. *)
let scale_of (env:param_env) (s:slot int) : Tot (outcome int eval_error) =
  match s with
  | SlotLit n -> Ok n
  | SlotParam name ->
    (match assoc name env with
     | Some (Int v) -> Ok v
     | Some _ -> Error (TypeError ("rounding scale: param '" ^ name ^ "' is not bound to an int"))
     | None -> Error (UnboundParam name (names env)))

(* A row that fits its schema: the one fact `List.item` needs. *)
type row_of (n:nat) = r:list cell{len r = n}

(* F#: `evalExpr env cols row e`, clause for clause and in evaluation order. `Case`'s loop returns
   `None` where production's `go []` falls through to the `else` expression, so the fall-through
   is taken HERE, in the arm, and the loop recurses only over the list — the same evaluation, in
   the same order. `evalArgs` accumulates and reverses; `eval_args` builds the same list. *)
let rec eval_expr (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (x:col_expr)
  : Tot (outcome cell eval_error) (decreases x) =
  match x with
  | Col name ->
    (match index_of name cols with
     | Some i -> Ok (nth row i)
     | None -> Error (UnknownColumn name (names cols)))
  | Lit c -> Ok c
  | Param name ->
    (match assoc name env with
     | Some c -> Ok c
     | None -> Error (UnboundParam name (names env)))
  | Binary op a b ->
    (match eval_expr pr env cols row a with
     | Error err -> Error err
     | Ok av ->
       (match eval_expr pr env cols row b with
        | Error err -> Error err
        | Ok bv -> pr.binary op av bv))
  | Not inner ->
    (match eval_expr pr env cols row inner with
     | Error err -> Error err
     | Ok (Bool b) -> Ok (Bool (not b))
     | Ok Null -> Ok Null
     | Ok _ -> Error (TypeError "not of a non-bool"))
  | Coalesce xs -> eval_coalesce pr env cols row xs
  | Case cases els ->
    (match eval_case pr env cols row cases with
     | Some r -> r
     | None -> eval_expr pr env cols row els)
  | Cast ty inner ->
    (match eval_expr pr env cols row inner with
     | Error err -> Error err
     | Ok v -> pr.cast_cell ty v)
  | InList subject items ->
    (match eval_expr pr env cols row subject with
     | Error err -> Error err
     | Ok Null -> Ok Null
     | Ok sv -> eval_in pr env cols row sv false items)
  | IsNull inner ->
    (match eval_expr pr env cols row inner with
     | Error err -> Error err
     | Ok Null -> Ok (Bool true)
     | Ok _ -> Ok (Bool false))
  (* A list param resolves by substitution BEFORE evaluation; one that reaches here is unbound. *)
  | InParam _ name -> Error (UnboundParam name (names env))
  (* A `now` resolves against a pinned clock BEFORE evaluation; one that reaches here has none. *)
  | Now grain -> Error (UnpinnedClock grain)
  | ApplyFn fn args ->
    (match eval_args pr env cols row args with
     | Error err -> Error err
     | Ok vs -> pr.apply_fn fn vs)
  (* Phase 277: the scale, then the operands left to right, then the primitive. *)
  | Quotient a b r ->
    (match scale_of env r.r_scale with
     | Error err -> Error err
     | Ok n ->
       (match eval_expr pr env cols row a with
        | Error err -> Error err
        | Ok av ->
          (match eval_expr pr env cols row b with
           | Error err -> Error err
           | Ok bv -> pr.quotient r.r_mode n av bv)))
  | Rounded a r ->
    (match scale_of env r.r_scale with
     | Error err -> Error err
     | Ok n ->
       (match eval_expr pr env cols row a with
        | Error err -> Error err
        | Ok av -> pr.rounded r.r_mode n av))
  (* A conversion is RESOLVED by substitution before evaluation (section 13, `resolve_units`): every
     step entry point hands the evaluator a convert-free expression (`resolved_convert_free`), so
     this arm is met by no expression a step evaluates. F#'s `resolveExpr` resolves a stray one the
     same way at the point of resolution; the model keeps the evaluator over the alphabet. *)
  | Convert _ _ -> Error (TypeError "convert: unresolved")

(* `Coalesce`'s `go`: the first non-null value, `Null` when every one is null. *)
and eval_coalesce (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (xs:list col_expr)
  : Tot (outcome cell eval_error) (decreases xs) =
  match xs with
  | [] -> Ok Null
  | x :: rest ->
    (match eval_expr pr env cols row x with
     | Error err -> Error err
     | Ok Null -> eval_coalesce pr env cols row rest
     | Ok c -> Ok c)

(* `Case`'s `go`, up to the fall-through: `None` is production's `go [] -> evalExpr elseExpr`. *)
and eval_case (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cases:list (col_expr & col_expr))
  : Tot (option (outcome cell eval_error)) (decreases cases) =
  match cases with
  | [] -> None
  | (when_e, then_e) :: rest ->
    (match eval_expr pr env cols row when_e with
     | Error err -> Some (Error err)
     | Ok (Bool true) -> Some (eval_expr pr env cols row then_e)
     | Ok _ -> eval_case pr env cols row rest)

(* `InList`'s `go sawNull`: SQL three-valued membership — any equal is true; no match having seen
   a null is null. *)
and eval_in (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (sv:cell)
  (saw_null:bool) (items:list col_expr)
  : Tot (outcome cell eval_error) (decreases items) =
  match items with
  | [] -> Ok (if saw_null then Null else Bool false)
  | it :: rest ->
    (match eval_expr pr env cols row it with
     | Error err -> Error err
     | Ok Null -> eval_in pr env cols row sv true rest
     | Ok iv ->
       (match pr.compare sv iv with
        | Some 0 -> Ok (Bool true)
        | Some _ -> eval_in pr env cols row sv saw_null rest
        | None -> Error (TypeError "in: comparison between incompatible types")))

(* `ApplyFn`'s `evalArgs`: every argument, left to right, the first error wins. *)
and eval_args (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (args:list col_expr)
  : Tot (outcome (list cell) eval_error) (decreases args) =
  match args with
  | [] -> Ok []
  | a :: rest ->
    (match eval_expr pr env cols row a with
     | Error err -> Error err
     | Ok v ->
       (match eval_args pr env cols row rest with
        | Error err -> Error err
        | Ok vs -> Ok (v :: vs)))

(* ======================================================================================
   4. The frame's well-formedness, `evalFilter`, `evalDerive`, and `evalStep`'s dispatch.
   ====================================================================================== *)

(* Every row as wide as `n`. *)
let rec all_width (n:nat) (rows:list (list cell)) : Tot bool =
  match rows with
  | [] -> true
  | r :: t -> len r = n && all_width n t

(* A well-formed frame: every row as wide as the schema. `toFrame` produces one by construction
   (it pads short columns with `Null`), and `ofFrame` throws on anything else. *)
let wf (f:frame) : Tot bool = all_width (len f.cols) f.rows

(* A well-formed frame, as a type: what every step takes and every step returns. *)
type wframe = f:frame{wf f}

let rows_ok (n:nat) (r:outcome (list (list cell)) eval_error) : Tot bool =
  match r with
  | Ok rs -> all_width n rs
  | Error _ -> true

(* F#: `evalFilter env cols rows pred` — a row survives on `Ok (Bool true)`, any other `Ok` drops
   it, the first error wins. Production accumulates and reverses; this is the same list. *)
let rec filter_rows (pr:prims) (env:param_env) (cols:schema)
  (rows:list (list cell){all_width (len cols) rows}) (pred:col_expr)
  : Tot (r:outcome (list (list cell)) eval_error{rows_ok (len cols) r}) (decreases rows) =
  match rows with
  | [] -> Ok []
  | r :: rest ->
    (match eval_expr pr env cols r pred with
     | Error err -> Error err
     | Ok (Bool true) ->
       (match filter_rows pr env cols rest pred with
        | Error err -> Error err
        | Ok rs -> Ok (r :: rs))
     | Ok _ -> filter_rows pr env cols rest pred)

(* `evalDerive`'s `go`: the expression once per row, the first error wins; one cell per row. *)
let rec derive_cells (pr:prims) (env:param_env) (cols:schema)
  (rows:list (list cell){all_width (len cols) rows}) (x:col_expr)
  : Tot (r:outcome (list cell) eval_error{match r with Ok vs -> len vs = len rows | Error _ -> true})
        (decreases rows) =
  match rows with
  | [] -> Ok []
  | r :: rest ->
    (match eval_expr pr env cols r x with
     | Error err -> Error err
     | Ok v ->
       (match derive_cells pr env cols rest x with
        | Error err -> Error err
        | Ok vs -> Ok (v :: vs)))

(* F#: `Cell.typeOf` — the type a present cell carries, `None` for `Null`. *)
let type_of (c:cell) : Tot (option column_type) =
  match c with
  | Int _ -> Some IntType
  | Float _ -> Some FloatType
  | Bool _ -> Some BoolType
  | Str _ -> Some StringType
  | Date _ -> Some DateType
  | Timestamp _ -> Some TimestampType
  | Null -> None
  | Decimal _ -> Some DecimalType

(* F#: `ColumnType.widens` (the substrate's, `0.33.0`). *)
let widens (from target:column_type) : Tot bool =
  from = target || (from = IntType && target = FloatType) || (from = IntType && target = DecimalType)

(* F#: `widenColumnType acc t` — the join where `widens` relates the pair (the wider type), the
   EARLIER type where it relates neither way. `joinColumnType acc t` is `t` when `acc` widens into
   it and `acc` when `t` widens into `acc`, so the earlier-type fallback makes both of the last two
   cases `acc`. (Phase 321.) *)
let widen_type (acc t:column_type) : Tot column_type =
  if widens acc t then t else acc

(* F#: one step of `inferType`'s fold — a null leaves the type so far, a present cell joins it. *)
let step_type (acc:option column_type) (v:cell) : Tot (option column_type) =
  match type_of v, acc with
  | None, _ -> acc
  | Some ty, None -> Some ty
  | Some ty, Some a -> Some (widen_type a ty)

(* F#: `inferType`'s `go` — the present cells' types joined in row order. *)
let rec infer_from (acc:option column_type) (cells:list cell) : Tot (option column_type) (decreases cells) =
  match cells with
  | [] -> acc
  | v :: t -> infer_from (step_type acc v) t

(* F#: `inferType` — `go None cells |> Option.defaultValue StringType`. *)
let infer_type (cells:list cell) : Tot column_type =
  match infer_from None cells with
  | Some ty -> ty
  | None -> StringType

(* ======================================================================================
   The static typer (Phase 266), moved here and EXTRACTED by Phase 338: `evalDerive` reads it to
   type the column it derives, so the oracle carries it. Section 12's verdict reads the same
   definitions.
   ====================================================================================== *)

(* F#: `Typing` — what the typer knows of an expression's present values. *)
type typing =
  | Absent  : typing
  | Of      : column_type -> typing
  | Unknown : typing

let join (a b:typing) : Tot typing =
  match a, b with
  | Absent, t -> t
  | t, Absent -> t
  | Of x, Of y -> if x = y then Of x else Unknown
  | _ -> Unknown

(* F#: `List.fold join Absent ts` — the left fold, as written. *)
let rec fold_join (acc:typing) (ts:list typing) : Tot typing (decreases ts) =
  match ts with
  | [] -> acc
  | t :: rest -> fold_join (join acc t) rest

let join_all (ts:list typing) : Tot typing = fold_join Absent ts

let of_cell (c:cell) : Tot typing =
  match type_of c with
  | Some ty -> Of ty
  | None -> Absent

let numeric_t (t:typing) : Tot bool =
  match t with
  | Of IntType | Of FloatType -> true
  | _ -> false

(* Phase 277 — the exact family: a decimal, or an int, which promotes to one losslessly. *)
let exact_t (t:typing) : Tot bool =
  match t with
  | Of IntType | Of DecimalType -> true
  | _ -> false

(* Two exact operands at least one of which is a decimal: F# `decimalPair`, the typer's and the
   verdict's. *)
let decimal_pair (a b:typing) : Tot bool =
  exact_t a && exact_t b && (a = Of DecimalType || b = Of DecimalType)

let bool_like (t:typing) : Tot bool =
  match t with
  | Absent | Of BoolType -> true
  | _ -> false

let is_str (t:typing) : Tot bool =
  match t with
  | Absent | Of StringType -> true
  | _ -> false

let same_scalar (a b:typing) : Tot bool =
  match a, b with
  | Of x, Of y -> x = y
  | _ -> false

(* F#: `Typing.binary`. *)
let typing_binary (op:bin_op) (a b:typing) : Tot typing =
  let null_prop (decide:unit -> typing) : typing =
    match a, b with
    | Absent, _ | _, Absent -> Absent
    | _ -> decide () in
  match op with
  | Add | Sub | Mul ->
    null_prop (fun () ->
      if a = Of IntType && b = Of IntType then Of IntType
      else if numeric_t a && numeric_t b then Of FloatType
      else if decimal_pair a b then Of DecimalType
      else Unknown)
  | Div -> null_prop (fun () -> if numeric_t a && numeric_t b then Of FloatType else Unknown)
  | Mod ->
    null_prop (fun () ->
      if a = Of IntType && b = Of IntType then Of IntType
      else if decimal_pair a b then Of DecimalType
      else Unknown)
  | Eq | Ne | Lt | Le | Gt | Ge ->
    null_prop (fun () ->
      if (numeric_t a && numeric_t b) || (exact_t a && exact_t b) || same_scalar a b then Of BoolType
      else Unknown)
  | And | Or -> if bool_like a && bool_like b then join a b else Unknown
  | Contains | StartsWith | EndsWith ->
    null_prop (fun () -> if a = Of StringType && b = Of StringType then Of BoolType else Unknown)

(* F#: `Typing.not'`. *)
let typing_not (a:typing) : Tot typing =
  match a with
  | Absent -> Absent
  | Of BoolType -> Of BoolType
  | _ -> Unknown

(* F#: `Typing.cast`. *)
let typing_cast (ty:column_type) (a:typing) : Tot typing =
  match a with
  | Absent -> Absent
  | _ -> Of ty

(* F#: `Typing.inList`. *)
let typing_in_list (subject:typing) : Tot typing =
  match subject with
  | Absent -> Absent
  | _ -> Of BoolType

let rec any_absent (ts:list typing) : Tot bool =
  match ts with
  | [] -> false
  | Absent :: _ -> true
  | _ :: rest -> any_absent rest

(* F#: `Typing.applyFn`, function by function. *)
let typing_apply_fn (fn:scalar_fn) (ts:list typing) : Tot typing =
  let unary (decide:typing -> typing) : typing =
    match ts with
    | [Absent] -> Absent
    | [t] -> decide t
    | _ -> Absent in
  match fn with
  | Abs ->
    unary (fun t ->
      match t with
      | Of IntType -> Of IntType
      | Of FloatType -> Of FloatType
      | Of DecimalType -> Of DecimalType
      | _ -> Unknown)
  (* Phase 413: an undecided operand may be a decimal, so the answer is undecided too. *)
  | Round | Floor | Ceil ->
    unary (fun t -> match t with Of DecimalType -> Of DecimalType | Unknown -> Unknown | _ -> Of FloatType)
  | Sqrt -> unary (fun _ -> Of FloatType)
  (* Phase 557 (D43): the transcendentals answer a float; a power's type over two typed operands
     is decided by the exponent's SIGN where both are ints, which the typings do not carry
     (`typing_pow_lit` reads a literal exponent; otherwise the cells decide), undecided where an
     operand is, and a float on every other pair. *)
  | Exp | Ln | Log10 -> unary (fun _ -> Of FloatType)
  | Pow ->
    (match ts with
     | [Absent; _] | [_; Absent] -> Absent
     | [Of IntType; Of IntType] -> Unknown
     | [Unknown; _] | [_; Unknown] -> Unknown
     | [_; _] -> Of FloatType
     | _ -> Absent)
  | Length -> unary (fun _ -> Of IntType)
  | Lower | Upper | Trim -> unary (fun _ -> Of StringType)
  | Substr ->
    (match ts with
     | [Absent; _; _] -> Absent
     | [_; _; _] -> Of StringType
     | _ -> Absent)
  | DatePart ->
    (match ts with
     | [_; Absent] -> Absent
     | [_; _] -> Of IntType
     | _ -> Absent)
  | Concat -> (match ts with [] -> Absent | _ -> if any_absent ts then Absent else Of StringType)
  | Replace -> (match ts with [_; _; _] -> if any_absent ts then Absent else Of StringType | _ -> Absent)
  | DateDiffDays -> (match ts with [_; _] -> if any_absent ts then Absent else Of IntType | _ -> Absent)
  | Least | Greatest -> (match ts with [] -> Absent | _ -> if any_absent ts then Absent else join_all ts)
  | IndexOf -> (match ts with [_; _] -> if any_absent ts then Absent else Of IntType | _ -> Absent)

(* F#: `Typing.powLit` (Phase 557, D43) — a power under a LITERAL integer exponent: an int base
   answers an int at or above zero (the exact routine) and a float below (the reciprocal); an
   undecided base may be an int; every other base is a float. *)
let typing_pow_lit (n:int) (b:typing) : Tot typing =
  match b with
  | Absent -> Absent
  | Of IntType -> if n >= 0 then Of IntType else Of FloatType
  | Unknown -> Unknown
  | Of _ -> Of FloatType

(* F#: `Typing.rounded` (Phase 277). *)
let typing_rounded (a:typing) : Tot typing =
  match a with
  | Absent -> Absent
  | Of IntType | Of DecimalType -> Of DecimalType
  | _ -> Unknown

(* F#: `Typing.quotient` (Phase 277). *)
let typing_quotient (a b:typing) : Tot typing =
  match a, b with
  | Absent, _ | _, Absent -> Absent
  | _ -> if exact_t a && exact_t b then Of DecimalType else Unknown

(* F#: `typing cols e` — the static typing over a schema, arm for arm. `colType` is the first
   column of that name, as `assoc` is. *)
let rec typing_of (cols:schema) (x:col_expr) : Tot typing (decreases x) =
  match x with
  | Col n -> (match assoc n cols with Some ty -> Of ty | None -> Unknown)
  | Lit c -> of_cell c
  | Param _ | Now _ -> Unknown
  | Binary op a b -> typing_binary op (typing_of cols a) (typing_of cols b)
  | Not a -> typing_not (typing_of cols a)
  | Coalesce xs -> join_all (typings_of cols xs)
  | Case cases els -> join_all (typing_of cols els :: typings_thens cols cases)
  | Cast ty a -> typing_cast ty (typing_of cols a)
  (* Phase 557: a literal integer exponent decides a power's type by its sign. *)
  | ApplyFn Pow [b; Lit (Int n)] -> typing_pow_lit n (typing_of cols b)
  | ApplyFn fn args -> typing_apply_fn fn (typings_of cols args)
  | InList a _ -> typing_in_list (typing_of cols a)
  | IsNull _ -> Of BoolType
  | InParam a _ -> typing_in_list (typing_of cols a)
  | Quotient a b _ -> typing_quotient (typing_of cols a) (typing_of cols b)
  | Rounded a _ -> typing_rounded (typing_of cols a)
  (* Phase 429: a conversion answers a float — the typing of the cast it resolves to. *)
  | Convert a _ -> typing_cast FloatType (typing_of cols a)
and typings_of (cols:schema) (xs:list col_expr) : Tot (list typing) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> typing_of cols x :: typings_of cols rest
and typings_thens (cols:schema) (cases:list (col_expr & col_expr)) : Tot (list typing) (decreases cases) =
  match cases with
  | [] -> []
  | (_, t) :: rest -> typing_of cols t :: typings_thens cols rest


(* F#: `armsHave ty cols e` (Phase 338) — does an arm the derived column's value is drawn from,
   through `Case` and `Coalesce`, carry the decided type `ty`? *)
let rec arms_have (ty:column_type) (cols:schema) (x:col_expr) : Tot bool (decreases x) =
  match x with
  | Coalesce xs -> arms_have_list ty cols xs
  | Case cases els -> arms_have ty cols els || arms_have_thens ty cols cases
  | _ -> typing_of cols x = Of ty
and arms_have_list (ty:column_type) (cols:schema) (xs:list col_expr) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | x :: rest -> arms_have ty cols x || arms_have_list ty cols rest
and arms_have_thens (ty:column_type) (cols:schema) (cases:list (col_expr & col_expr))
  : Tot bool (decreases cases) =
  match cases with
  | [] -> false
  | (_, t) :: rest -> arms_have ty cols t || arms_have_thens ty cols rest

(* F#: `DerivedTyping` (Phase 338) — how a derived column is typed. *)
type derived_typing =
  | Decided : column_type -> derived_typing
  | ByCells : derived_typing
  | Refused : derived_typing

(* F#: `derivedTyping cols e` — a float arm beside a decimal arm is refused; the typer's decided
   type is the column's on every frame; `Absent` is `StringType`; `Unknown` is the cells'. *)
let derived_typing_of (cols:schema) (x:col_expr) : Tot derived_typing =
  if arms_have FloatType cols x && arms_have DecimalType cols x then Refused
  else
    match typing_of cols x with
    | Of ty -> Decided ty
    | Absent -> Decided StringType
    | Unknown -> ByCells

(* F#: `bindScale env r` (Phase 277) — a rounding's scale slot bound from the env, only to an
   `Int`; a cell of another shape leaves the param, so evaluation names the slot. *)
let bind_scale (env:param_env) (r:rounding) : Tot rounding =
  match r.r_scale with
  | SlotParam n -> (match assoc n env with Some (Int v) -> { r with r_scale = SlotLit v } | _ -> r)
  | SlotLit _ -> r

(* F#: `ColExpr.substitute env e` — every bound `Param` becomes its cell, clause for clause. *)
let rec substitute (env:param_env) (x:col_expr) : Tot col_expr (decreases x) =
  match x with
  | Col _ | Lit _ | Now _ -> x
  | Param n -> (match assoc n env with Some c -> Lit c | None -> x)
  | Binary op a b -> Binary op (substitute env a) (substitute env b)
  | Not a -> Not (substitute env a)
  | Coalesce xs -> Coalesce (substitute_list env xs)
  | Case cases els -> Case (substitute_cases env cases) (substitute env els)
  | Cast ty a -> Cast ty (substitute env a)
  | ApplyFn fn xs -> ApplyFn fn (substitute_list env xs)
  | InList a items -> InList (substitute env a) (substitute_list env items)
  | IsNull a -> IsNull (substitute env a)
  | InParam a n -> InParam (substitute env a) n
  | Quotient a b r -> Quotient (substitute env a) (substitute env b) (bind_scale env r)
  | Rounded a r -> Rounded (substitute env a) (bind_scale env r)
  | Convert a u -> Convert (substitute env a) u
and substitute_list (env:param_env) (xs:list col_expr) : Tot (list col_expr) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> substitute env x :: substitute_list env rest
and substitute_cases (env:param_env) (cases:list (col_expr & col_expr))
  : Tot (list (col_expr & col_expr)) (decreases cases) =
  match cases with
  | [] -> []
  | (w, t) :: rest -> (substitute env w, substitute env t) :: substitute_cases env rest

(* F#: `derivedTypingIn env cols e` (Phase 413) — how an EVALUATION types the derived column: the
   static rule where it decides or refuses; where it leaves the column to the cells, the type the
   same rule decides over the expression with the env's params substituted, and never a refusal. *)
let derived_typing_in (env:param_env) (cols:schema) (x:col_expr) : Tot derived_typing =
  match derived_typing_of cols x with
  | ByCells -> (match derived_typing_of cols (substitute env x) with Decided ty -> Decided ty | _ -> ByCells)
  | dt -> dt

(* F#: `floatBesideDecimal column` — the refusal, its text byte for byte. *)
let float_beside_decimal (column:string) : Tot eval_error =
  TypeError ("derived column '" ^ column ^ "' joins a float and a decimal: cast one to the other's type first - Cast(decimal, ...) to keep the digits exact, Cast(float, ...) to compute approximately")

(* Does a present cell of type `ty` occur? *)
let rec has_type (ty:column_type) (cells:list cell) : Tot bool =
  match cells with
  | [] -> false
  | c :: rest -> type_of c = Some ty || has_type ty rest

(* F#: `ColumnType.tag` (the model's unitless timestamp is the seconds one). *)
let type_tag (ty:column_type) : Tot string =
  match ty with
  | IntType -> "int"
  | FloatType -> "float"
  | BoolType -> "bool"
  | StringType -> "string"
  | DateType -> "date"
  | TimestampType -> "timestamp"
  | DecimalType -> "decimal"

(* F#: `typesBesideEachOther column a b` (D18) — the refusal, its text byte for byte. *)
let types_beside (column:string) (a b:column_type) : Tot eval_error =
  TypeError ("derived column '" ^ column ^ "' holds a " ^ type_tag a ^ " beside a " ^ type_tag b ^ ", which no column type holds together: cast one to the other's type first")

(* F#: `joinColumnType a b` answers nothing — a pair no widening relates either way. *)
let disjoint_types (a b:column_type) : Tot bool = not (widens a b) && not (widens b a)

(* F#: `typeFromCells`' `disjoint` — the FIRST pair of the fold the join does not relate: the type
   so far beside the present cell's, in row order. *)
let rec first_disjoint (acc:option column_type) (cells:list cell)
  : Tot (option (column_type & column_type)) (decreases cells) =
  match cells with
  | [] -> None
  | v :: t ->
    (match type_of v, acc with
     | Some ty, Some a -> if disjoint_types a ty then Some (a, ty) else first_disjoint (step_type acc v) t
     | _ -> first_disjoint (step_type acc v) t)

(* F#: `columnTypeBy dt column count cellAt` — the decided type, or the cells' widening join
   refusing a float beside a decimal, then (D18, modelled by Phase 470) two types no column type
   holds together — the first such pair, named as the fold met it (`typeFromCells`). *)
let column_type_by (dt:derived_typing) (column:string) (cells:list cell)
  : Tot (outcome column_type eval_error) =
  match dt with
  | Decided ty -> Ok ty
  | ByCells ->
    if has_type FloatType cells && has_type DecimalType cells then Error (float_beside_decimal column)
    else
      (match first_disjoint None cells with
       | Some (a, b) -> Error (types_beside column a b)
       | None -> Ok (infer_type cells))
  | Refused -> Error (float_beside_decimal column)

(* ======================================================================================
   The packing (Phase 470, D38; Phase 472) — F#: `Vec.packAt ty count posOf cells`, as the column
   it builds reads back through `Vec.cellAt`. An int in a float column is carried as the float of
   its value, in a decimal column as the decimal of its value (Core `1.0.0`, Phase 423) — on the
   boxed form as on the typed carrier since Phase 472, so a cell's reading is a function of the
   cell and the column's type ALONE; every other cell reads back as itself. (Until Phase 472 the
   packing decided a VERDICT over the whole column — typed, or boxed with every cell as it was —
   so one unrelated row changed how every stable int read; the verdict, its premise
   `packs_as_is` on the reorder theorem, and the walks' tracking of it are gone.) `Frame.fst`'s
   `pack_cell` is proved equal to this one (`pack_cell_is_pipeline`, D41).

   One thing this reads as a cell's own text, by the premise `pipeline-temporal-cells-canonical`
   (`proofs.json`): a date or a timestamp the typed carrier reads back as the canonical text of
   its value, which IS the cell's text when that text is canonical — every primitive produces a
   canonical one, and only a literal can carry another into a derive — so `pack_cell` carries a
   temporal cell as itself where `packAt`'s typed carrier re-renders it. *)

(* The cell as the column of `ty` reads it back, typed or boxed. *)
let pack_cell (pr:prims) (ty:column_type) (c:cell) : Tot cell =
  match ty, c with
  | FloatType, Int v -> Float (pr.float_of_int v)
  | DecimalType, Int v -> Decimal (pr.int_text v)
  | _ -> c

let rec map_cells (g:cell -> cell) (cells:list cell) : Tot (l:list cell{len l = len cells}) (decreases cells) =
  match cells with
  | [] -> []
  | c :: rest -> g c :: map_cells g rest

(* THE PACKING: `packAt` read back cell by cell. The ONE definition every derive in every model
   packs through (`eval_derive` here, the walks' `Incremental.pack_cache`). *)
let pack_cells (pr:prims) (ty:column_type) (cells:list cell) : Tot (l:list cell{len l = len cells}) =
  map_cells (pack_cell pr ty) cells

(* F#: `f.Cols |> List.mapi (fun j (n, t) -> if j = i then n, ty else n, t)`. *)
let rec retype_at (i:nat) (ty:column_type) (cols:schema) : Tot schema (decreases cols) =
  match cols with
  | [] -> []
  | (n, t) :: rest -> if i = 0 then (n, ty) :: rest else (n, t) :: retype_at (i - 1) ty rest

(* F#: `List.map2 (fun row c -> row |> List.mapi (fun j cell -> if j = i then c else cell))`. The
   refinement is `List.map2`'s own precondition (it throws on unequal lengths). *)
let rec zip_replace (i:nat) (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Tot (list (list cell)) (decreases rows) =
  match rows, cells with
  | [], [] -> []
  | r :: rt, v :: vt -> set_at i v r :: zip_replace i rt vt

(* F#: `List.map2 (fun row c -> row @ [ c ])`. *)
let rec zip_append (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Tot (list (list cell)) (decreases rows) =
  match rows, cells with
  | [], [] -> []
  | r :: rt, v :: vt -> app r [v] :: zip_append rt vt

let rec len_retype_at (i:nat) (ty:column_type) (cols:schema)
  : Lemma (ensures len (retype_at i ty cols) == len cols) (decreases cols) =
  match cols with
  | [] -> ()
  | _ :: rest -> if i = 0 then () else len_retype_at (i - 1) ty rest

let rec width_replace (n:nat) (i:nat) (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Lemma (requires all_width n rows) (ensures all_width n (zip_replace i rows cells))
          (decreases rows) =
  match rows, cells with
  | [], [] -> ()
  | r :: rt, v :: vt -> len_set_at i v r; width_replace n i rt vt

let rec width_append (n:nat) (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Lemma (requires all_width n rows) (ensures all_width (n + 1) (zip_append rows cells))
          (decreases rows) =
  match rows, cells with
  | [], [] -> ()
  | r :: rt, v :: vt -> len_app r [v]; width_append n rt vt

(* F#: `evalDerive env f name expr` — the static refusal before any row (Phase 338), then the
   expression once per row, the column's type by `derivedTyping` (the decided type, or the cells'),
   the cells PACKED under that type as the frame's column carries them (`Vec.packAt`, Phase 470 —
   until then the model held them raw, D37 item 4), then replace the named column in place or
   append it. *)
let eval_derive (pr:prims) (env:param_env) (f:wframe) (name:string) (x:col_expr)
  : Tot (outcome wframe eval_error) =
  let dt = derived_typing_in env f.cols x in
  match dt with
  | Refused -> Error (float_beside_decimal name)
  | _ ->
  match derive_cells pr env f.cols f.rows x with
  | Error err -> Error err
  | Ok cells ->
  match column_type_by dt name cells with
  | Error err -> Error err
  | Ok ty ->
    let vs = pack_cells pr ty cells in
    (match index_of name f.cols with
     | Some i ->
       len_retype_at i ty f.cols;
       width_replace (len f.cols) i f.rows vs;
       Ok ({ cols = retype_at i ty f.cols; rows = zip_replace i f.rows vs })
     | None ->
       len_app f.cols [(name, ty)];
       width_append (len f.cols) f.rows vs;
       Ok ({ cols = app f.cols [(name, ty)]; rows = zip_append f.rows vs }))

(* THE SECOND PARAMETER. `evalStep resolve env` restricted to the twelve verbs that evaluate no
   expression, the resolver and the env closed over as the F# closure closes over them. Its TYPE
   is the whole of its contract: a well-formed frame in, a well-formed frame or a named error out. *)
type other_fn = wframe -> transform -> outcome wframe eval_error

(* F#: `evalStep resolve env f t` — `Filter` and `Derive` to the two evaluators above, every
   other verb to its primitive. *)
let eval_step (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (t:transform)
  : Tot (outcome wframe eval_error) =
  match t with
  | Filter pred ->
    (match filter_rows pr env f.cols f.rows pred with
     | Error err -> Error err
     | Ok rs -> Ok ({ cols = f.cols; rows = rs }))
  | Derive name x -> eval_derive pr env f name x
  | _ -> other f t

(* ======================================================================================
   5. The driver — `evalPipelineWithInEnvCounted`'s loop and the two entry points:

        let rec go f evaluated =
            function
            | [] -> Ok(ofFrame f, evaluated)
            | step :: rest ->
                let cost = costOf f step
                evalStep resolve env f step
                |> Result.bind (fun f' -> go f' (evaluated + cost) rest)
        go (toFrame input) 0 pipeline

      The loop is stated over ANY step evaluator (`step_fn`) — the lemmas about counting are
      about the fold and hold for every one — and the entry points fix it at `eval_step`, as
      production does. `toFrame` / `ofFrame` are the identity here because the model holds the
      row-major form.
   ====================================================================================== *)

(* A step evaluator of the driver's shape: `eval_step pr other env` is one. *)
type step_fn (e:Type0) = wframe -> transform -> outcome wframe e

(* F#: `go`. *)
let rec go (#e:Type0) (step:step_fn e) (f:wframe) (evaluated:nat) (p:list transform)
  : Tot (outcome (wframe & nat) e) (decreases p) =
  match p with
  | [] -> Ok (f, evaluated)
  | s :: rest ->
    let cost = cost_of f s in
    result_bind (step f s) (fun f' -> go step f' (evaluated + cost) rest)

(* F#: `evalPipelineWithInEnvCounted resolve env pipeline input`. *)
let eval_counted (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Tot (outcome (wframe & nat) eval_error) =
  go (eval_step pr other env) input 0 p

(* F#: `evalPipelineWithInEnv resolve env pipeline input` —
   `evalPipelineWithInEnvCounted resolve env pipeline input |> Result.map fst`. *)
let eval_uncounted (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Tot (outcome wframe eval_error) =
  result_map fst (eval_counted pr other env p input)

(* ======================================================================================
   6. The walk, read off the driver: whether every step succeeds, which error the first failing
      step raises, and what the walk costs. These are the theorems' vocabulary, not the source's
      — production carries the same information inside `go`'s recursion.
   ====================================================================================== *)

(* Every step along the walk from `f` succeeds. *)
let rec walk_ok (#e:Type0) (step:step_fn e) (f:wframe) (p:list transform) : Tot bool (decreases p) =
  match p with
  | [] -> true
  | s :: rest ->
    (match step f s with
     | Ok f' -> walk_ok step f' rest
     | Error _ -> false)

(* The error of the first failing step along the walk, if any. *)
let rec first_error (#e:Type0) (step:step_fn e) (f:wframe) (p:list transform)
  : Tot (option e) (decreases p) =
  match p with
  | [] -> None
  | s :: rest ->
    (match step f s with
     | Ok f' -> first_error step f' rest
     | Error err -> Some err)

(* The cost the walk accumulates, charged step by step where each step stands. *)
let rec cost (#e:Type0) (step:step_fn e) (f:wframe) (p:list transform) : Tot nat (decreases p) =
  match p with
  | [] -> 0
  | s :: rest ->
    (match step f s with
     | Ok f' -> cost_of f s + cost step f' rest
     | Error _ -> cost_of f s)

(* ======================================================================================
   7. Totality — `eval_total`.
   ====================================================================================== *)

(* The driver returns `Ok` exactly when the walk succeeds. *)
let rec go_ok_iff (#e:Type0) (step:step_fn e) (f:wframe) (n:nat) (p:list transform)
  : Lemma (ensures Ok? (go step f n p) <==> walk_ok step f p) (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_ok_iff step f' (n + cost_of f s) rest
     | Error _ -> ())

(* On a successful walk the count is the walk's cost over the count carried in. *)
let rec go_count (#e:Type0) (step:step_fn e) (f:wframe) (n:nat) (p:list transform)
  : Lemma (requires walk_ok step f p)
          (ensures (match go step f n p with
                    | Ok (_, m) -> m == n + cost step f p
                    | Error _ -> False))
          (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_count step f' (n + cost_of f s) rest
     | Error _ -> ())

(* On a failing walk the driver returns the first failing step's own error, verbatim. *)
let rec go_error (#e:Type0) (step:step_fn e) (f:wframe) (n:nat) (p:list transform)
  : Lemma (requires not (walk_ok step f p))
          (ensures (match go step f n p, first_error step f p with
                    | Error err, Some err' -> err == err'
                    | _ -> False))
          (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_error step f' (n + cost_of f s) rest
     | Error _ -> ())

(* THE THEOREM. Every pipeline over every well-formed input reaches `Ok` with a well-formed frame
   and the walk's cost, or the first failing step's named error — and nothing else. The driver
   adds no refusal of its own, and neither does the expression evaluator: every error it returns
   is one of its arms' or a primitive's. *)
let eval_total (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Lemma (ensures
      (walk_ok (eval_step pr other env) input p /\
       (match eval_counted pr other env p input with
        | Ok (_, m) -> m == cost (eval_step pr other env) input p
        | Error _ -> False))
      \/
      (not (walk_ok (eval_step pr other env) input p) /\
       (match eval_counted pr other env p input, first_error (eval_step pr other env) input p with
        | Error err, Some err' -> err == err'
        | _ -> False))) =
  if walk_ok (eval_step pr other env) input p
  then go_count (eval_step pr other env) input 0 p
  else go_error (eval_step pr other env) input 0 p

(* ======================================================================================
   8. Budget monotonicity — `budget_monotone`.
   ====================================================================================== *)

(* The fold over a concatenation is the fold over the prefix, continued over the suffix from
   the prefix's frame and count. *)
let rec go_app (#e:Type0) (step:step_fn e) (f:wframe) (n:nat) (p q:list transform)
  : Lemma (ensures go step f n (app p q) ==
                   (match go step f n p with
                    | Ok (f', m) -> go step f' m q
                    | Error err -> Error err))
          (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_app step f' (n + cost_of f s) rest q
     | Error _ -> ())

(* A count never goes down: the driver only ever adds. *)
let rec go_count_ge (#e:Type0) (step:step_fn e) (f:wframe) (n:nat) (p:list transform)
  : Lemma (ensures (match go step f n p with
                    | Ok (_, m) -> n <= m
                    | Error _ -> True))
          (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_count_ge step f' (n + cost_of f s) rest
     | Error _ -> ())

(* THE THEOREM. The count is monotone in the pipeline prefix: a pipeline that evaluates has every
   prefix evaluate, at a count no larger. *)
let budget_monotone (pr:prims) (other:other_fn) (env:param_env) (input:wframe) (p q:list transform)
  : Lemma (requires Ok? (eval_counted pr other env (app p q) input))
          (ensures (match eval_counted pr other env p input, eval_counted pr other env (app p q) input with
                    | Ok (_, m), Ok (_, m') -> m <= m'
                    | _ -> False)) =
  go_app (eval_step pr other env) input 0 p q;
  (match go (eval_step pr other env) input 0 p with
   | Ok (f', m) -> go_count_ge (eval_step pr other env) f' m q
   | Error _ -> ())

(* ======================================================================================
   9. The §21.8 premise, and what the count means under it — `work_bounded`.

      `Limits.max_expr_nodes` bounds "`ColExpr` nodes in ONE expression". Nothing under `src/`
      counts them (the finding); here the count is a definition and the bound a hypothesis. The
      WORK the count stands for is not a definition any more: it is the number of `evalExpr`
      invocations the evaluator modelled in section 3 makes, read off it (`expr_visits`), and
      the bound on it is proved (`visits_le_nodes`, `rows_visits_le`).
   ====================================================================================== *)

(* The nodes of an expression: one per constructor occurrence, through every list it carries. *)
let rec expr_nodes (e:col_expr) : Tot nat (decreases e) =
  match e with
  | Col _ -> 1
  | Lit _ -> 1
  | Param _ -> 1
  | Now _ -> 1
  | Binary _ a b -> 1 + expr_nodes a + expr_nodes b
  | Not x -> 1 + expr_nodes x
  | Cast _ x -> 1 + expr_nodes x
  | IsNull x -> 1 + expr_nodes x
  | InParam x _ -> 1 + expr_nodes x
  | Coalesce xs -> 1 + exprs_nodes xs
  | ApplyFn _ xs -> 1 + exprs_nodes xs
  | InList x items -> 1 + expr_nodes x + exprs_nodes items
  | Case cases els -> 1 + pairs_nodes cases + expr_nodes els
  | Quotient a b _ -> 1 + expr_nodes a + expr_nodes b
  | Rounded a _ -> 1 + expr_nodes a
  | Convert a _ -> 1 + expr_nodes a
and exprs_nodes (l:list col_expr) : Tot nat (decreases l) =
  match l with
  | [] -> 0
  | x :: t -> expr_nodes x + exprs_nodes t
and pairs_nodes (l:list (col_expr & col_expr)) : Tot nat (decreases l) =
  match l with
  | [] -> 0
  | (w, t) :: r -> expr_nodes w + expr_nodes t + pairs_nodes r

(* The expressions a step evaluates per row — `evalStep`'s `Filter` and `Derive` arms are the
   only ones that reach `evalExpr`; every other verb carries no `ColExpr`. *)
let step_exprs (s:transform) : Tot (list col_expr) =
  match s with
  | Filter e -> [e]
  | Derive _ e -> [e]
  | _ -> []

(* Every expression in the list is within the §21.8 limit. *)
let rec all_within (l:list col_expr) : Tot bool =
  match l with
  | [] -> true
  | e :: t -> expr_nodes e <= max_expr_nodes && all_within t

(* THE PREMISE: every expression the pipeline evaluates is within `Limits.max_expr_nodes`. *)
let rec within_limit (p:list transform) : Tot bool =
  match p with
  | [] -> true
  | s :: rest -> all_within (step_exprs s) && within_limit rest

(* The `evalExpr` invocations evaluating `x` on `row` makes, itself included, following every
   short circuit exactly as `eval_expr` takes it: an operand after a failure is never reached, a
   `Coalesce` stops at its first non-null, a `Case` at its first true `when` (its `else` is read
   only when none was), an `InList` at its first match (and reads no item when its subject is
   null), an `ApplyFn` at its first failing argument. `InParam` and `Now` refuse without reading
   their payload, as production does. *)
let rec expr_visits (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (x:col_expr)
  : Tot nat (decreases x) =
  match x with
  | Col _ -> 1
  | Lit _ -> 1
  | Param _ -> 1
  | InParam _ _ -> 1
  | Now _ -> 1
  | Binary _ a b ->
    1 + expr_visits pr env cols row a
      + (match eval_expr pr env cols row a with
         | Ok _ -> expr_visits pr env cols row b
         | Error _ -> 0)
  | Not a -> 1 + expr_visits pr env cols row a
  | Cast _ a -> 1 + expr_visits pr env cols row a
  | IsNull a -> 1 + expr_visits pr env cols row a
  | Coalesce xs -> 1 + coalesce_visits pr env cols row xs
  | Case cases els ->
    1 + case_visits pr env cols row cases
      + (match eval_case pr env cols row cases with
         | Some _ -> 0
         | None -> expr_visits pr env cols row els)
  | InList subject items ->
    1 + expr_visits pr env cols row subject
      + (match eval_expr pr env cols row subject with
         | Error _ -> 0
         | Ok Null -> 0
         | Ok sv -> in_visits pr env cols row sv items)
  | ApplyFn _ args -> 1 + args_visits pr env cols row args
  | Quotient a b r ->
    1 + (match scale_of env r.r_scale with
         | Error _ -> 0
         | Ok _ ->
           expr_visits pr env cols row a
           + (match eval_expr pr env cols row a with
              | Ok _ -> expr_visits pr env cols row b
              | Error _ -> 0))
  | Rounded a r ->
    1 + (match scale_of env r.r_scale with
         | Error _ -> 0
         | Ok _ -> expr_visits pr env cols row a)
  | Convert _ _ -> 1

and coalesce_visits (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (xs:list col_expr)
  : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | x :: rest ->
    expr_visits pr env cols row x
    + (match eval_expr pr env cols row x with
       | Ok Null -> coalesce_visits pr env cols row rest
       | _ -> 0)

and case_visits (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cases:list (col_expr & col_expr))
  : Tot nat (decreases cases) =
  match cases with
  | [] -> 0
  | (when_e, then_e) :: rest ->
    expr_visits pr env cols row when_e
    + (match eval_expr pr env cols row when_e with
       | Error _ -> 0
       | Ok (Bool true) -> expr_visits pr env cols row then_e
       | Ok _ -> case_visits pr env cols row rest)

(* `sawNull` steers `eval_in`'s answer, not its walk, so the count does not carry it. *)
and in_visits (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (sv:cell)
  (items:list col_expr)
  : Tot nat (decreases items) =
  match items with
  | [] -> 0
  | it :: rest ->
    expr_visits pr env cols row it
    + (match eval_expr pr env cols row it with
       | Error _ -> 0
       | Ok Null -> in_visits pr env cols row sv rest
       | Ok iv ->
         (match pr.compare sv iv with
          | Some 0 -> 0
          | Some _ -> in_visits pr env cols row sv rest
          | None -> 0))

and args_visits (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (args:list col_expr)
  : Tot nat (decreases args) =
  match args with
  | [] -> 0
  | a :: rest ->
    expr_visits pr env cols row a
    + (match eval_expr pr env cols row a with
       | Ok _ -> args_visits pr env cols row rest
       | Error _ -> 0)

(* THE LEMMA. One row's evaluation of `x` makes at most `expr_nodes x` invocations: the evaluator
   is structural on the expression and reads a node at most once. Over any primitives — none of
   them can re-enter the evaluator — and any row. *)
let rec visits_le_nodes (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (x:col_expr)
  : Lemma (ensures expr_visits pr env cols row x <= expr_nodes x) (decreases x) =
  match x with
  | Binary _ a b -> visits_le_nodes pr env cols row a; visits_le_nodes pr env cols row b
  | Not a -> visits_le_nodes pr env cols row a
  | Cast _ a -> visits_le_nodes pr env cols row a
  | IsNull a -> visits_le_nodes pr env cols row a
  | Coalesce xs -> coalesce_le pr env cols row xs
  | ApplyFn _ args -> args_le pr env cols row args
  | Case cases els -> case_le pr env cols row cases; visits_le_nodes pr env cols row els
  | InList subject items ->
    visits_le_nodes pr env cols row subject;
    (match eval_expr pr env cols row subject with
     | Ok sv -> in_le pr env cols row sv items
     | Error _ -> ())
  | Quotient a b _ -> visits_le_nodes pr env cols row a; visits_le_nodes pr env cols row b
  | Rounded a _ -> visits_le_nodes pr env cols row a
  | _ -> ()

and coalesce_le (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (xs:list col_expr)
  : Lemma (ensures coalesce_visits pr env cols row xs <= exprs_nodes xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> visits_le_nodes pr env cols row x; coalesce_le pr env cols row rest

and case_le (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cases:list (col_expr & col_expr))
  : Lemma (ensures case_visits pr env cols row cases <= pairs_nodes cases) (decreases cases) =
  match cases with
  | [] -> ()
  | (when_e, then_e) :: rest ->
    visits_le_nodes pr env cols row when_e;
    visits_le_nodes pr env cols row then_e;
    case_le pr env cols row rest

and in_le (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (sv:cell) (items:list col_expr)
  : Lemma (ensures in_visits pr env cols row sv items <= exprs_nodes items) (decreases items) =
  match items with
  | [] -> ()
  | it :: rest -> visits_le_nodes pr env cols row it; in_le pr env cols row sv rest

and args_le (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (args:list col_expr)
  : Lemma (ensures args_visits pr env cols row args <= exprs_nodes args) (decreases args) =
  match args with
  | [] -> ()
  | a :: rest -> visits_le_nodes pr env cols row a; args_le pr env cols row rest

(* Over a step's rows: the invocations `evalFilter` / `evalDerive` make, evaluating the expression
   once per row and stopping at the first row that fails (both loops do). *)
let rec rows_visits (pr:prims) (env:param_env) (cols:schema)
  (rows:list (list cell){all_width (len cols) rows}) (x:col_expr)
  : Tot nat (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest ->
    expr_visits pr env cols r x
    + (match eval_expr pr env cols r x with
       | Ok _ -> rows_visits pr env cols rest x
       | Error _ -> 0)

(* THE LEMMA. A step's invocations are at most its rows times its expression's nodes. *)
let rec rows_visits_le (pr:prims) (env:param_env) (cols:schema)
  (rows:list (list cell){all_width (len cols) rows}) (x:col_expr)
  : Lemma (ensures rows_visits pr env cols rows x <= len rows * expr_nodes x) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    visits_le_nodes pr env cols r x;
    rows_visits_le pr env cols rest x;
    FStar.Math.Lemmas.distributivity_add_left 1 (len rest) (expr_nodes x)

(* The expression work one step does: the invocations its evaluator makes over its rows, read off
   the concrete evaluator. The twelve other verbs evaluate no expression — the assumption the
   header names, and the one `costOf` already makes in charging them nothing. *)
let step_work (pr:prims) (env:param_env) (f:wframe) (s:transform) : Tot nat =
  match s with
  | Filter e -> rows_visits pr env f.cols f.rows e
  | Derive _ e -> rows_visits pr env f.cols f.rows e
  | _ -> 0

(* The expression work the walk does, charged where each step stands, as `cost` is. *)
let rec work (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (p:list transform)
  : Tot nat (decreases p) =
  match p with
  | [] -> 0
  | s :: rest ->
    (match eval_step pr other env f s with
     | Ok f' -> step_work pr env f s + work pr other env f' rest
     | Error _ -> step_work pr env f s)

(* One step within the limit does at most its charge times the limit of work. *)
let step_work_bounded (pr:prims) (env:param_env) (f:wframe) (s:transform)
  : Lemma (requires all_within (step_exprs s))
          (ensures step_work pr env f s <= cost_of f s * max_expr_nodes) =
  match s with
  | Filter e ->
    rows_visits_le pr env f.cols f.rows e;
    FStar.Math.Lemmas.lemma_mult_le_left (len f.rows) (expr_nodes e) max_expr_nodes
  | Derive _ e ->
    rows_visits_le pr env f.cols f.rows e;
    FStar.Math.Lemmas.lemma_mult_le_left (len f.rows) (expr_nodes e) max_expr_nodes
  | _ -> ()

(* THE THEOREM. Under the §21.8 premise the expression work a walk does — the `evalExpr`
   invocations the modelled evaluator makes — is at most the count it reports times the limit:
   the count bounds the work, with the format's own constant. Unconditional for the two
   expression-evaluating steps; for the twelve others it rests on their evaluating no expression. *)
let rec work_bounded (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (p:list transform)
  : Lemma (requires within_limit p)
          (ensures work pr other env f p <= cost (eval_step pr other env) f p * max_expr_nodes)
          (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    step_work_bounded pr env f s;
    (match eval_step pr other env f s with
     | Ok f' ->
       work_bounded pr other env f' rest;
       FStar.Math.Lemmas.distributivity_add_left (cost_of f s) (cost (eval_step pr other env) f' rest) max_expr_nodes
     | Error _ -> ())

(* THE FINDING, as a theorem. A pipeline OUTSIDE the limit whose every step succeeds evaluates to
   `Ok`: the driver has no clause that reads the bound, so the limit is a premise a caller may
   assume and never a refusal the evaluator performs. Goes red the day `go` gains one. *)
let over_limit_not_refused (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Lemma (requires not (within_limit p) /\ walk_ok (eval_step pr other env) input p)
          (ensures Ok? (eval_counted pr other env p input)) =
  go_ok_iff (eval_step pr other env) input 0 p

(* ======================================================================================
   10. The uncounted entry point is the counted one projected — `uncounted_is_projection`.
   ====================================================================================== *)

(* THE IDENTITY. `evalPipelineWithInEnv = evalPipelineWithInEnvCounted |> Result.map fst`. It is
   the definition, and it is stated so the ladder carries the fact the phase was chartered to
   prove as an agreement between two paths: there is one path. *)
let uncounted_is_projection (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Lemma (ensures eval_uncounted pr other env p input ==
                   result_map fst (eval_counted pr other env p input)) = ()

(* And so the uncounted path succeeds exactly when the walk does, with the counted path's frame. *)
let uncounted_ok_iff (pr:prims) (other:other_fn) (env:param_env) (p:list transform) (input:wframe)
  : Lemma (ensures (Ok? (eval_uncounted pr other env p input) <==> walk_ok (eval_step pr other env) input p) /\
                   (match eval_uncounted pr other env p input, eval_counted pr other env p input with
                    | Ok t, Ok (t', _) -> t == t'
                    | Error err, Error err' -> err == err'
                    | _ -> False)) =
  go_ok_iff (eval_step pr other env) input 0 p

(* ======================================================================================
   11. The planner's reorder (Phase 269) — a total step's removal from a filtered row's path
       preserves the driver's result.

   `Plan.rewrite` moves a `Filter` ahead of the `Derive` it follows. On a row the filter drops,
   the derive is then never evaluated: the step is REMOVED from that row's path. The theorem
   `derive_then_filter` says when that changes nothing: the derive answers `Ok` on every row of
   the frame (the totality the verdict of section 12 decides), the filter reads no column the
   derive writes and every column it reads exists before the derive (so its answer on a row is
   the same with or without the derived cell, and so is its refusal), and the derived column's
   type is DECIDED by the schema (Phase 338: `derived_typing_of` is `Decided`, so the type is the
   same over the kept rows as over all of them, because it reads no row; Phase 269 had the
   narrower premise that every derived cell is a string or a null). Under those three the two orders fold to the
   same frame and the same first error, and `reorder_in_context` carries the equality to any
   pipeline the pair sits in, through `go_app`.

   Every definition here is `noextract`: the planner is not modelled as a clause of the oracle
   (its F# is held to the reference by `Conformance.plannerLaws`), and the extraction the leg
   diffs must stay what Phase 234 committed.
   ====================================================================================== *)

noextract
let rec mem (n:string) (l:list string) : Tot bool =
  match l with
  | [] -> false
  | h :: t -> h = n || mem n t

(* F#: `Planner.exprCols` — every column an expression reads, in occurrence order. *)
noextract
let rec reads (x:col_expr) : Tot (list string) (decreases x) =
  match x with
  | Col n -> [n]
  | Lit _ | Param _ | Now _ -> []
  | Binary _ a b -> app (reads a) (reads b)
  | Not a | Cast _ a | IsNull a | InParam a _ -> reads a
  | Coalesce xs | ApplyFn _ xs -> reads_list xs
  | Case cases els -> app (reads_cases cases) (reads els)
  | InList a items -> app (reads a) (reads_list items)
  | Quotient a b _ -> app (reads a) (reads b)
  | Rounded a _ -> reads a
  | Convert a _ -> reads a
and reads_list (xs:list col_expr) : Tot (list string) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> app (reads x) (reads_list rest)
and reads_cases (cs:list (col_expr & col_expr)) : Tot (list string) (decreases cs) =
  match cs with
  | [] -> []
  | (w, t) :: rest -> app (reads w) (app (reads t) (reads_cases rest))

(* `List.tryItem` — `nth` without the range obligation, for lemmas whose statement would
   otherwise have to establish a length before it could be read. *)
noextract
let rec nth_opt (#a:Type0) (l:list a) (j:nat) : Tot (option a) (decreases l) =
  match l with
  | [] -> None
  | x :: t -> if j = 0 then Some x else nth_opt t (j - 1)

let rec nth_opt_nth (#a:Type0) (l:list a) (j:nat{j < len l})
  : Lemma (ensures nth_opt l j == Some (nth l j)) (decreases l) =
  match l with
  | x :: t -> if j = 0 then () else nth_opt_nth t (j - 1)

let rec nth_opt_set_at (#a:Type0) (i:nat) (v:a) (l:list a) (j:nat)
  : Lemma (requires j <> i) (ensures nth_opt (set_at i v l) j == nth_opt l j) (decreases l) =
  match l with
  | [] -> ()
  | x :: t -> if i = 0 then () else if j = 0 then () else nth_opt_set_at (i - 1) v t (j - 1)

let rec nth_opt_app_left (#a:Type0) (l m:list a) (j:nat)
  : Lemma (requires j < len l) (ensures nth_opt (app l m) j == nth_opt l j) (decreases l) =
  match l with
  | x :: t -> if j = 0 then () else nth_opt_app_left t m (j - 1)

(* A retype changes no name, so no index. *)
let rec index_of_retype_at (n:string) (i:nat) (ty:column_type) (cols:schema)
  : Lemma (ensures index_of n (retype_at i ty cols) == index_of n cols) (decreases cols) =
  match cols with
  | [] -> ()
  | _ :: rest -> if i = 0 then () else index_of_retype_at n (i - 1) ty rest

(* A name found before an append is found at the same index after it. *)
let rec index_of_app_found (#b:Type0) (n:string) (l m:list (string & b))
  : Lemma (requires Some? (index_of n l)) (ensures index_of n (app l m) == index_of n l) (decreases l) =
  match l with
  | (h, _) :: t -> if h = n then () else index_of_app_found n t m

(* Two names at one index are one name. *)
let rec index_of_distinct (#b:Type0) (n m:string) (l:list (string & b)) (j:nat)
  : Lemma (requires index_of n l == Some j /\ index_of m l == Some j) (ensures n == m) (decreases l) =
  match l with
  | (h, _) :: t ->
    if h = n then ()
    else if h = m then ()
    else index_of_distinct n m t (j - 1)

(* Two rows over two schemas answer the same cell for every name in `ns`, each name found in
   both — what a predicate that reads only `ns` needs to answer the same on both. *)
noextract
let rec agrees (cols:schema) (row:list cell) (cols':schema) (row':list cell) (ns:list string) : Tot bool =
  match ns with
  | [] -> true
  | n :: rest ->
    (match index_of n cols, index_of n cols' with
     | Some j, Some j' -> nth_opt row j = nth_opt row' j' && agrees cols row cols' row' rest
     | _ -> false)

let rec agrees_app (cols:schema) (row:list cell) (cols':schema) (row':list cell) (l m:list string)
  : Lemma (requires agrees cols row cols' row' (app l m))
          (ensures agrees cols row cols' row' l /\ agrees cols row cols' row' m) (decreases l) =
  match l with
  | [] -> ()
  | _ :: rest -> agrees_app cols row cols' row' rest m

(* Every name in `ns` is not `name` and is a column of `cols`: the filter's reads, as the
   planner's rule requires them (`declineReorder`'s second and third clauses). *)
noextract
let rec closed_not (cols:schema) (name:string) (ns:list string) : Tot bool =
  match ns with
  | [] -> true
  | n :: rest -> n <> name && Some? (index_of n cols) && closed_not cols name rest

(* THE EXPRESSION LEMMA. An expression answers the same on two rows that agree on every column
   it reads — value for value, error for error, through every short circuit. *)
let rec eval_extends (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cols':schema) (row':row_of (len cols')) (x:col_expr)
  : Lemma (requires agrees cols row cols' row' (reads x))
          (ensures eval_expr pr env cols row x == eval_expr pr env cols' row' x)
          (decreases x) =
  match x with
  | Col n ->
    (match index_of n cols, index_of n cols' with
     | Some j, Some j' -> nth_opt_nth row j; nth_opt_nth row' j'
     | _ -> ())
  | Lit _ | Param _ | Now _ | InParam _ _ -> ()
  | Binary _ a b ->
    agrees_app cols row cols' row' (reads a) (reads b);
    eval_extends pr env cols row cols' row' a;
    (match eval_expr pr env cols row a with
     | Error _ -> ()
     | Ok _ -> eval_extends pr env cols row cols' row' b)
  | Not a | Cast _ a | IsNull a -> eval_extends pr env cols row cols' row' a
  | Coalesce xs -> extends_coalesce pr env cols row cols' row' xs
  | Case cases els ->
    agrees_app cols row cols' row' (reads_cases cases) (reads els);
    extends_case pr env cols row cols' row' cases;
    (match eval_case pr env cols row cases with
     | Some _ -> ()
     | None -> eval_extends pr env cols row cols' row' els)
  | InList a items ->
    agrees_app cols row cols' row' (reads a) (reads_list items);
    eval_extends pr env cols row cols' row' a;
    (match eval_expr pr env cols row a with
     | Error _ -> ()
     | Ok Null -> ()
     | Ok sv -> extends_in pr env cols row cols' row' sv false items)
  | ApplyFn _ args -> extends_args pr env cols row cols' row' args
  | Quotient a b _ ->
    agrees_app cols row cols' row' (reads a) (reads b);
    eval_extends pr env cols row cols' row' a;
    (match eval_expr pr env cols row a with
     | Error _ -> ()
     | Ok _ -> eval_extends pr env cols row cols' row' b)
  | Rounded a _ -> eval_extends pr env cols row cols' row' a
  | Convert _ _ -> ()
and extends_coalesce (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cols':schema) (row':row_of (len cols')) (xs:list col_expr)
  : Lemma (requires agrees cols row cols' row' (reads_list xs))
          (ensures eval_coalesce pr env cols row xs == eval_coalesce pr env cols' row' xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    agrees_app cols row cols' row' (reads x) (reads_list rest);
    eval_extends pr env cols row cols' row' x;
    (match eval_expr pr env cols row x with
     | Error _ -> ()
     | Ok Null -> extends_coalesce pr env cols row cols' row' rest
     | Ok _ -> ())
and extends_case (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cols':schema) (row':row_of (len cols')) (cases:list (col_expr & col_expr))
  : Lemma (requires agrees cols row cols' row' (reads_cases cases))
          (ensures eval_case pr env cols row cases == eval_case pr env cols' row' cases)
          (decreases cases) =
  match cases with
  | [] -> ()
  | (w, t) :: rest ->
    agrees_app cols row cols' row' (reads w) (app (reads t) (reads_cases rest));
    agrees_app cols row cols' row' (reads t) (reads_cases rest);
    eval_extends pr env cols row cols' row' w;
    (match eval_expr pr env cols row w with
     | Error _ -> ()
     | Ok (Bool true) -> eval_extends pr env cols row cols' row' t
     | Ok _ -> extends_case pr env cols row cols' row' rest)
and extends_in (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cols':schema) (row':row_of (len cols')) (sv:cell) (saw_null:bool) (items:list col_expr)
  : Lemma (requires agrees cols row cols' row' (reads_list items))
          (ensures eval_in pr env cols row sv saw_null items == eval_in pr env cols' row' sv saw_null items)
          (decreases items) =
  match items with
  | [] -> ()
  | it :: rest ->
    agrees_app cols row cols' row' (reads it) (reads_list rest);
    eval_extends pr env cols row cols' row' it;
    (match eval_expr pr env cols row it with
     | Error _ -> ()
     | Ok Null -> extends_in pr env cols row cols' row' sv true rest
     | Ok iv ->
       (match pr.compare sv iv with
        | Some 0 -> ()
        | Some _ -> extends_in pr env cols row cols' row' sv saw_null rest
        | None -> ()))
and extends_args (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols))
  (cols':schema) (row':row_of (len cols')) (args:list col_expr)
  : Lemma (requires agrees cols row cols' row' (reads_list args))
          (ensures eval_args pr env cols row args == eval_args pr env cols' row' args)
          (decreases args) =
  match args with
  | [] -> ()
  | a :: rest ->
    agrees_app cols row cols' row' (reads a) (reads_list rest);
    eval_extends pr env cols row cols' row' a;
    (match eval_expr pr env cols row a with
     | Error _ -> ()
     | Ok _ -> extends_args pr env cols row cols' row' rest)

(* The two ways `eval_derive` extends a row — a cell replaced in place, a cell appended — each
   agree with the row on every column the filter reads. *)
let rec agrees_replace (cols:schema) (row:list cell) (i:nat) (name:string) (ty:column_type) (v:cell) (ns:list string)
  : Lemma (requires index_of name cols == Some i /\ closed_not cols name ns)
          (ensures agrees cols row (retype_at i ty cols) (set_at i v row) ns) (decreases ns) =
  match ns with
  | [] -> ()
  | n :: rest ->
    index_of_retype_at n i ty cols;
    (match index_of n cols with
     | Some j ->
       if j = i then index_of_distinct n name cols j
       else (nth_opt_set_at i v row j; agrees_replace cols row i name ty v rest)
     | None -> ())

let rec agrees_append (cols:schema) (row:list cell{len row = len cols}) (name:string) (ty:column_type) (v:cell) (ns:list string)
  : Lemma (requires closed_not cols name ns)
          (ensures agrees cols row (app cols [(name, ty)]) (app row [v]) ns) (decreases ns) =
  match ns with
  | [] -> ()
  | n :: rest ->
    (match index_of n cols with
     | Some j ->
       index_of_app_found n cols [(name, ty)];
       nth_opt_app_left row [v] j;
       agrees_append cols row name ty v rest
     | None -> ())

(* The two ways `eval_derive` extends a row — a cell replaced in place at the column's index, a
   cell appended — as one shape, so the row lemma is stated once. *)
noextract
type ext_kind =
  | ExtReplace : nat -> ext_kind
  | ExtAppend  : ext_kind

noextract
let ext_row (k:ext_kind) (r:list cell) (v:cell) : Tot (list cell) =
  match k with
  | ExtReplace i -> set_at i v r
  | ExtAppend -> app r [v]

noextract
let ext_cols (k:ext_kind) (name:string) (ty:column_type) (cols:schema) : Tot schema =
  match k with
  | ExtReplace i -> retype_at i ty cols
  | ExtAppend -> app cols [(name, ty)]

(* The shape `eval_derive` takes for `name` over `cols`. *)
noextract
let ext_of (k:ext_kind) (name:string) (cols:schema) : Tot bool =
  match k with
  | ExtReplace i -> index_of name cols = Some i
  | ExtAppend -> None? (index_of name cols)

noextract
let rec zip_ext (k:ext_kind) (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Tot (list (list cell)) (decreases rows) =
  match rows, cells with
  | [], [] -> []
  | r :: rt, v :: vt -> ext_row k r v :: zip_ext k rt vt

let rec zip_replace_is_ext (i:nat) (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Lemma (ensures zip_replace i rows cells == zip_ext (ExtReplace i) rows cells) (decreases rows) =
  match rows, cells with
  | [], [] -> ()
  | _ :: rt, _ :: vt -> zip_replace_is_ext i rt vt

let rec zip_append_is_ext (rows:list (list cell)) (cells:list cell{len cells = len rows})
  : Lemma (ensures zip_append rows cells == zip_ext ExtAppend rows cells) (decreases rows) =
  match rows, cells with
  | [], [] -> ()
  | _ :: rt, _ :: vt -> zip_append_is_ext rt vt

let len_ext_row (k:ext_kind) (name:string) (ty:column_type) (cols:schema) (r:list cell{len r = len cols}) (v:cell)
  : Lemma (ensures len (ext_row k r v) = len (ext_cols k name ty cols)) =
  match k with
  | ExtReplace i -> len_set_at i v r; len_retype_at i ty cols
  | ExtAppend -> len_app r [v]; len_app cols [(name, ty)]

let agrees_ext (k:ext_kind) (cols:schema) (row:list cell{len row = len cols}) (name:string) (ty:column_type) (v:cell) (ns:list string)
  : Lemma (requires closed_not cols name ns /\ ext_of k name cols)
          (ensures agrees cols row (ext_cols k name ty cols) (ext_row k row v) ns) =
  match k with
  | ExtReplace i -> agrees_replace cols row i name ty v ns
  | ExtAppend -> agrees_append cols row name ty v ns

(* THE ROW LEMMA. Filtering the derived rows answers what filtering the rows answers — the same
   first error, or the kept rows, each extended by the cell the derive gives it, read through the
   per-cell map `g` the derived column went through (the packing, Phase 472: a function of the
   cell alone, so it commutes with the filter's selection); and the derive over the kept rows
   alone answers `Ok`, with cells drawn from the cells over all of them. *)
let rec filter_ext (pr:prims) (env:param_env) (cols:schema) (k:ext_kind) (name:string) (ty:column_type) (g:cell -> cell)
  (p x:col_expr) (rows:list (list cell){all_width (len cols) rows}) (ws:list cell{len ws = len rows})
  : Lemma (requires closed_not cols name (reads p) /\ ext_of k name cols
                    /\ derive_cells pr env cols rows x == Ok ws
                    /\ all_width (len (ext_cols k name ty cols)) (zip_ext k rows (map_cells g ws)))
          (ensures (match filter_rows pr env (ext_cols k name ty cols) (zip_ext k rows (map_cells g ws)) p,
                          filter_rows pr env cols rows p with
                    | Error e, Error e' -> e == e'
                    | Ok rs', Ok rs ->
                      (match derive_cells pr env cols rs x with
                       | Ok ws' -> rs' == zip_ext k rs (map_cells g ws')
                       | Error _ -> False)
                    | _ -> False))
          (decreases rows) =
  match rows, ws with
  | [], [] -> ()
  | r :: rt, w :: wt ->
    (match eval_expr pr env cols r x with
     | Ok _ ->
       len_ext_row k name ty cols r (g w);
       agrees_ext k cols r name ty (g w) (reads p);
       eval_extends pr env cols r (ext_cols k name ty cols) (ext_row k r (g w)) p;
       (match eval_expr pr env cols r p with
        | Error _ -> ()
        | Ok _ -> filter_ext pr env cols k name ty g p x rt wt)
     | Error _ -> ())

#push-options "--fuel 4 --ifuel 2 --z3rlimit 120"
(* The theorem, one extension shape at a time: the derived column replaced in place ... *)
let derive_then_filter_replace (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (name:string) (x p:col_expr) (i:nat)
  : Lemma (requires Ok? (derive_cells pr env f.cols f.rows x)
                    /\ Decided? (derived_typing_of f.cols x)
                    /\ closed_not f.cols name (reads p)
                    /\ index_of name f.cols == Some i)
          (ensures eval_uncounted pr other env [Derive name x; Filter p] f ==
                   eval_uncounted pr other env [Filter p; Derive name x] f) =
  let ty = Decided?._0 (derived_typing_of f.cols x) in
  match derive_cells pr env f.cols f.rows x with
  | Ok ws ->
    let vs = pack_cells pr ty ws in
    len_retype_at i ty f.cols;
    width_replace (len f.cols) i f.rows vs;
    zip_replace_is_ext i f.rows vs;
    let f1 : wframe = { cols = retype_at i ty f.cols; rows = zip_replace i f.rows vs } in
    assert (eval_derive pr env f name x == Ok f1);
    assert (ext_cols (ExtReplace i) name ty f.cols == f1.cols);
    assert (zip_ext (ExtReplace i) f.rows vs == f1.rows);
    filter_ext pr env f.cols (ExtReplace i) name ty (pack_cell pr ty) p x f.rows ws;
    (match filter_rows pr env f.cols f.rows p with
     | Error e -> assert (filter_rows pr env f1.cols f1.rows p == Error e)
     | Ok rs ->
       let f2 : wframe = { cols = f.cols; rows = rs } in
       assert (eval_step pr other env f (Filter p) == Ok f2);
       (match derive_cells pr env f.cols rs x with
        | Ok ws' ->
          let vs' = pack_cells pr ty ws' in
          zip_replace_is_ext i rs vs';
          len_retype_at i ty f.cols;
          width_replace (len f.cols) i rs vs';
          let f3 : wframe = { cols = retype_at i ty f.cols; rows = zip_replace i rs vs' } in
          assert (eval_derive pr env f2 name x == Ok f3);
          assert (filter_rows pr env f1.cols f1.rows p == Ok f3.rows);
          assert (eval_step pr other env f1 (Filter p) == Ok f3)
        | Error _ -> ()))
  | Error _ -> ()

(* ... and appended. *)
let derive_then_filter_append (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (name:string) (x p:col_expr)
  : Lemma (requires Ok? (derive_cells pr env f.cols f.rows x)
                    /\ Decided? (derived_typing_of f.cols x)
                    /\ closed_not f.cols name (reads p)
                    /\ None? (index_of name f.cols))
          (ensures eval_uncounted pr other env [Derive name x; Filter p] f ==
                   eval_uncounted pr other env [Filter p; Derive name x] f) =
  let ty = Decided?._0 (derived_typing_of f.cols x) in
  match derive_cells pr env f.cols f.rows x with
  | Ok ws ->
    let vs = pack_cells pr ty ws in
    len_app f.cols [(name, ty)];
    width_append (len f.cols) f.rows vs;
    zip_append_is_ext f.rows vs;
    let f1 : wframe = { cols = app f.cols [(name, ty)]; rows = zip_append f.rows vs } in
    assert (eval_derive pr env f name x == Ok f1);
    assert (ext_cols ExtAppend name ty f.cols == f1.cols);
    assert (zip_ext ExtAppend f.rows vs == f1.rows);
    filter_ext pr env f.cols ExtAppend name ty (pack_cell pr ty) p x f.rows ws;
    (match filter_rows pr env f.cols f.rows p with
     | Error e -> assert (filter_rows pr env f1.cols f1.rows p == Error e)
     | Ok rs ->
       let f2 : wframe = { cols = f.cols; rows = rs } in
       assert (eval_step pr other env f (Filter p) == Ok f2);
       (match derive_cells pr env f.cols rs x with
        | Ok ws' ->
          let vs' = pack_cells pr ty ws' in
          zip_append_is_ext rs vs';
          width_append (len f.cols) rs vs';
          let f3 : wframe = { cols = app f.cols [(name, ty)]; rows = zip_append rs vs' } in
          assert (eval_derive pr env f2 name x == Ok f3);
          assert (filter_rows pr env f1.cols f1.rows p == Ok f3.rows);
          assert (eval_step pr other env f1 (Filter p) == Ok f3)
        | Error _ -> ()))
  | Error _ -> ()
#pop-options

(* THE THEOREM. Over a frame on which the derive answers `Ok`, its column's type decided by the
   schema, and a filter that reads neither the derived column nor any the frame lacks, the derive
   then the filter and the filter then the derive fold to the same frame, or the same first error:
   the derive is removed from every dropped row's path and nothing is lost. *)
let derive_then_filter (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (name:string) (x p:col_expr)
  : Lemma (requires Ok? (derive_cells pr env f.cols f.rows x)
                    /\ Decided? (derived_typing_of f.cols x)
                    /\ closed_not f.cols name (reads p))
          (ensures eval_uncounted pr other env [Derive name x; Filter p] f ==
                   eval_uncounted pr other env [Filter p; Derive name x] f) =
  match index_of name f.cols with
  | Some i -> derive_then_filter_replace pr other env f name x p i
  | None -> derive_then_filter_append pr other env f name x p

(* The frame a walk reaches does not depend on the count it was handed: the count is threaded
   beside the frame and read by nothing. *)
let rec go_frame_independent (#e:Type0) (step:step_fn e) (f:wframe) (n m:nat) (p:list transform)
  : Lemma (ensures result_map fst (go step f n p) == result_map fst (go step f m p)) (decreases p) =
  match p with
  | [] -> ()
  | s :: rest ->
    (match step f s with
     | Ok f' -> go_frame_independent step f' (n + cost_of f s) (m + cost_of f s) rest
     | Error _ -> ())

(* THE COROLLARY IN CONTEXT. Wherever the pair sits in a pipeline, with the theorem's premises
   holding on the frame the prefix reaches, the whole pipeline folds to the same answer. *)
let reorder_in_context (pr:prims) (other:other_fn) (env:param_env) (pre post:list transform) (input:wframe)
  (name:string) (x p:col_expr)
  : Lemma (requires (match eval_uncounted pr other env pre input with
                     | Ok f ->
                       Ok? (derive_cells pr env f.cols f.rows x)
                       /\ Decided? (derived_typing_of f.cols x)
                       /\ closed_not f.cols name (reads p)
                     | Error _ -> True))
          (ensures eval_uncounted pr other env (app pre (app [Derive name x; Filter p] post)) input ==
                   eval_uncounted pr other env (app pre (app [Filter p; Derive name x] post)) input) =
  let step = eval_step pr other env in
  go_app step input 0 pre (app [Derive name x; Filter p] post);
  go_app step input 0 pre (app [Filter p; Derive name x] post);
  match go step input 0 pre with
  | Error _ -> ()
  | Ok (f, n) ->
    go_app step f n [Derive name x; Filter p] post;
    go_app step f n [Filter p; Derive name x] post;
    derive_then_filter pr other env f name x p;
    go_frame_independent step f n 0 [Derive name x; Filter p];
    go_frame_independent step f n 0 [Filter p; Derive name x];
    (match go step f n [Derive name x; Filter p], go step f n [Filter p; Derive name x] with
     | Ok (g, a), Ok (g', b) -> go_frame_independent step g a b post
     | _ -> ())

(* ======================================================================================
   12. The totality verdict (Phase 269) — `Plan.isTotal`'s expression half, modelled clause for
       clause over the typer (Phase 266), and proved SOUND over the modelled evaluator.

   `verdict_sound`: an expression the verdict admits over a schema answers `Ok` on every row
   that fits the schema, with a cell that fits the type the typer gave it. The proof is the
   mutual induction the evaluator's four loops make necessary, and it discharges every error
   the evaluator's OWN arms can raise — an unknown column, an unbound param, an unpinned clock,
   a `Not` of a non-bool, an incomparable membership — from the verdict's clauses. What it
   assumes is stated in ONE place, `admits`, and it is the fourth parameter of this module: the
   cell primitives answer `Ok`, with a cell of the typer's type, on exactly the operand
   shapes the verdict admits (an integer `Add` is not one of them; a `Float` one is). That
   record is the reading of `arith`, `castCell`, `applyScalar`, `compareCells`, `quotientCell` and
   `roundedCell` the F#
   verdict's every `true` is backed by, and `Conformance.plannerLaws` holds production to it
   over drawn tables; no theorem here reads a primitive's cell. Every theorem in this section
   is conditional on it, and on nothing else.

   The corollary `planner_reorder_sound` ties the two sections: the verdict's `true` on the
   derive (since Phase 338 the expression's verdict AND a decided column type, `Plan.isTotal`'s
   `Derive` arm), and a filter closed over the schema less the derived name — the clauses of
   `Planner.declineReorder`'s admission — are exactly the premises under which the reorder
   preserves the driver's result. `derive_type_rows_free` is Phase 338's acceptance in the model:
   a decided derive gives its column the same type over any two frames of one schema, an empty
   or an all-null one included — since Phase 413 also one decided only once the evaluation's params
   are substituted.
   ====================================================================================== *)

(* A cell fits a typing: `Absent` is the null, `Of ty` the null or a present cell of that type,
   `Unknown` anything. *)
noextract
let fits (t:typing) (c:cell) : Tot bool =
  match t with
  | Absent -> Null? c
  | Of ty -> Null? c || type_of c = Some ty
  | Unknown -> true

noextract
let rec cells_fit (ts:list typing) (cs:list cell) : Tot bool =
  match ts, cs with
  | [], [] -> true
  | t :: tr, c :: cr -> fits t c && cells_fit tr cr
  | _ -> false

(* A row fits its schema: cell by cell, the null or the column's type. *)
noextract
let rec row_typed (cols:schema) (row:list cell) : Tot bool =
  match cols, row with
  | [], [] -> true
  | (_, ty) :: ct, c :: rt -> fits (Of ty) c && row_typed ct rt
  | _ -> false

noextract
let rec rows_typed (cols:schema) (rows:list (list cell)) : Tot bool =
  match rows with
  | [] -> true
  | r :: rest -> row_typed cols r && rows_typed cols rest

(* ---- the verdict, clause for clause (F#: `Planner.exprTotal`) ---- *)

(* F#: `comparable`. *)
noextract
let comparable (a b:typing) : Tot bool =
  match a, b with
  | Absent, _ | _, Absent -> true
  | _ -> (numeric_t a && numeric_t b) || (exact_t a && exact_t b) || same_scalar a b

noextract
let rec all_comparable (t:typing) (ts:list typing) : Tot bool =
  match ts with
  | [] -> true
  | u :: rest -> comparable t u && all_comparable t rest

noextract
let rec present (ts:list typing) : Tot (list typing) =
  match ts with
  | [] -> []
  | Absent :: rest -> present rest
  | t :: rest -> t :: present rest

(* The `Binary` clause's admission, by operator. *)
noextract
let admit_binary (op:bin_op) (a b:typing) : Tot bool =
  match op with
  | Add | Sub | Mul ->
    (match a, b with
     | Absent, _ | _, Absent -> true
     | Of IntType, Of IntType -> false
     | _ -> (numeric_t a && numeric_t b) || decimal_pair a b)
  | Div ->
    (match a, b with
     | Absent, _ | _, Absent -> true
     | _ -> numeric_t a && numeric_t b)
  | Mod ->
    (match a, b with
     | Absent, _ | _, Absent -> true
     | _ -> decimal_pair a b)
  | Eq | Ne | Lt | Le | Gt | Ge -> comparable a b
  | And | Or -> bool_like a && bool_like b
  | Contains | StartsWith | EndsWith ->
    (match a, b with
     | Absent, _ | _, Absent -> true
     | _ -> is_str a && is_str b)

(* The `Cast` clause's admission. *)
noextract
let admit_cast (target:column_type) (t:typing) : Tot bool =
  match target, t with
  | _, Absent -> true
  | StringType, _ -> true
  | FloatType, Of IntType | FloatType, Of FloatType -> true
  | IntType, Of IntType | IntType, Of BoolType -> true
  | BoolType, Of BoolType | BoolType, Of IntType -> true
  | DateType, Of DateType | DateType, Of StringType -> true
  | TimestampType, Of TimestampType | TimestampType, Of StringType -> true
  | DecimalType, Of IntType | DecimalType, Of DecimalType -> true
  | _ -> false

(* The `ApplyFn` clause's admission over the argument typings. `Substr`'s start and length
   must also be non-null, which is a fact about the ARGUMENT EXPRESSIONS (`never_null`) rather
   than their typings, and is checked in `expr_total` beside this. *)
noextract
let admit_fn (fn:scalar_fn) (ts:list typing) : Tot bool =
  match fn with
  | Abs -> (match ts with [Absent] | [Of FloatType] | [Of DecimalType] -> true | _ -> false)
  | Round | Floor | Ceil -> (match ts with [Absent] | [Of DecimalType] -> true | [t] -> numeric_t t | _ -> false)
  | Sqrt -> (match ts with [Absent] -> true | [t] -> numeric_t t | _ -> false)
  (* Phase 557: the transcendentals answer a value or `Null` over every numeric cell; a power does
     too, except an int base under an int exponent, which can overflow the band. *)
  | Exp | Ln | Log10 -> (match ts with [Absent] -> true | [t] -> numeric_t t | _ -> false)
  | Pow ->
    (match ts with
     | [Absent; _] | [_; Absent] -> true
     | [Of IntType; Of IntType] -> false
     | [a; b] -> numeric_t a && numeric_t b
     | _ -> false)
  | Length | Lower | Upper | Trim -> (match ts with [t] -> is_str t | _ -> false)
  | Substr -> (match ts with [t0; Of IntType; Of IntType] -> is_str t0 | _ -> false)
  | DatePart | DateDiffDays -> false
  | Concat -> Cons? ts
  | Replace -> (match ts with [a; b; c] -> is_str a && is_str b && is_str c | _ -> false)
  | Least | Greatest ->
    (match ts with
     | [] -> false
     | _ -> (match present ts with [] -> true | first :: _ -> all_comparable first (present ts)))
  | IndexOf -> (match ts with [a; b] -> is_str a && is_str b | _ -> false)

(* F#: `Planner.exactOrAbsent` (Phase 277) — an operand a rounding admits. *)
noextract
let exact_or_absent (t:typing) : Tot bool =
  match t with
  | Absent | Of IntType | Of DecimalType -> true
  | _ -> false

(* F#: `Planner.scaleAdmitted` (Phase 277) — a literal scale in `0 .. 1000`. *)
noextract
let scale_admitted (r:rounding) : Tot bool =
  match r.r_scale with
  | SlotLit n -> 0 <= n && n <= 1000
  | SlotParam _ -> false

(* F#: `neverNull` — a present literal, or the presence test. *)
noextract
let never_null (x:col_expr) : Tot bool =
  match x with
  | Lit c -> not (Null? c)
  | IsNull _ -> true
  | _ -> false

noextract
let substr_args_never_null (fn:scalar_fn) (args:list col_expr) : Tot bool =
  match fn, args with
  | Substr, [_; a1; a2] -> never_null a1 && never_null a2
  | Substr, _ -> false
  | _ -> true

(* THE VERDICT, F#: `Planner.exprTotal`. *)
noextract
let rec expr_total (cols:schema) (x:col_expr) : Tot bool (decreases x) =
  match x with
  | Col n -> Some? (assoc n cols)
  | Lit _ -> true
  | Param _ | Now _ | InParam _ _ -> false
  | Binary op a b ->
    expr_total cols a && expr_total cols b && admit_binary op (typing_of cols a) (typing_of cols b)
  | Not a -> expr_total cols a && bool_like (typing_of cols a)
  | IsNull a -> expr_total cols a
  | Coalesce xs -> all_total cols xs
  | Case cases els -> all_total_cases cols cases && expr_total cols els
  | Cast ty a -> expr_total cols a && admit_cast ty (typing_of cols a)
  | InList a items ->
    expr_total cols a && all_total cols items && all_comparable (typing_of cols a) (typings_of cols items)
  | ApplyFn fn args ->
    all_total cols args && admit_fn fn (typings_of cols args) && substr_args_never_null fn args
  | Quotient a b r ->
    expr_total cols a && expr_total cols b && scale_admitted r
    && exact_or_absent (typing_of cols a) && exact_or_absent (typing_of cols b)
  | Rounded a r -> expr_total cols a && scale_admitted r && exact_or_absent (typing_of cols a)
  (* Phase 429: conservative — the verdict reads the expression as written, and a conversion's
     arithmetic is what it resolves to over the step's units. *)
  | Convert _ _ -> false
and all_total (cols:schema) (xs:list col_expr) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> expr_total cols x && all_total cols rest
and all_total_cases (cols:schema) (cases:list (col_expr & col_expr)) : Tot bool (decreases cases) =
  match cases with
  | [] -> true
  | (w, t) :: rest -> expr_total cols w && expr_total cols t && all_total_cases cols rest

(* ---- the assumption, in one place ---- *)

(* `Substr`'s start and length present, where the function is `Substr`. *)
noextract
let substr_args_present (fn:scalar_fn) (cs:list cell) : Tot bool =
  match fn, cs with
  | Substr, [_; a1; a2] -> not (Null? a1) && not (Null? a2)
  | Substr, _ -> false
  | _ -> true

(* Phase 557: where the verdict admits a power under a literal int exponent, the literal rule of
   `typing_of` and the general `typing_apply_fn` name one typing — the one pair they decide
   differently, an int base under an int exponent, is exactly the pair the verdict refuses. *)
let pow_lit_admitted (n:int) (tb:typing)
  : Lemma (requires admit_fn Pow [tb; Of IntType])
          (ensures typing_pow_lit n tb == typing_apply_fn Pow [tb; Of IntType]) = ()

(* THE ASSUMPTION. On the operand shapes the verdict admits, each primitive answers `Ok`, with
   a cell that fits the typing the typer assigns the node; and the pinned ordering compares any
   two present cells of comparable typings. It is what `arith`, `castCell`, `applyScalar` and
   `compareCells` do on those shapes — each `true` of the F# verdict cites the arm — and it is
   held to production by `Conformance.plannerLaws`; here it is the one hypothesis every theorem
   of this section is conditional on. *)
noextract
noeq type admits (pr:prims) = {
  binary_ok  : (op:bin_op) -> (ta:typing) -> (tb:typing) -> (a:cell) -> (b:cell) ->
               Lemma (requires admit_binary op ta tb /\ fits ta a /\ fits tb b)
                     (ensures (match pr.binary op a b with
                               | Ok c -> fits (typing_binary op ta tb) c
                               | Error _ -> False));
  cast_ok    : (ty:column_type) -> (t:typing) -> (c:cell) ->
               Lemma (requires admit_cast ty t /\ fits t c)
                     (ensures (match pr.cast_cell ty c with
                               | Ok r -> fits (typing_cast ty t) r
                               | Error _ -> False));
  apply_ok   : (fn:scalar_fn) -> (ts:list typing) -> (cs:list cell) ->
               Lemma (requires admit_fn fn ts /\ cells_fit ts cs /\ substr_args_present fn cs)
                     (ensures (match pr.apply_fn fn cs with
                               | Ok r -> fits (typing_apply_fn fn ts) r
                               | Error _ -> False));
  compare_ok : (ta:typing) -> (tb:typing) -> (a:cell) -> (b:cell) ->
               Lemma (requires comparable ta tb /\ fits ta a /\ fits tb b /\ not (Null? a) /\ not (Null? b))
                     (ensures Some? (pr.compare a b));
  (* Phase 277: over exact (or null) operands and a scale in range, the two rounding primitives
     answer, a decimal or null. *)
  quotient_ok : (m:rounding_mode) -> (n:int) -> (ta:typing) -> (tb:typing) -> (a:cell) -> (b:cell) ->
               Lemma (requires 0 <= n /\ n <= 1000 /\ exact_or_absent ta /\ exact_or_absent tb
                               /\ fits ta a /\ fits tb b)
                     (ensures (match pr.quotient m n a b with
                               | Ok c -> fits (typing_quotient ta tb) c
                               | Error _ -> False));
  rounded_ok : (m:rounding_mode) -> (n:int) -> (ta:typing) -> (a:cell) ->
               Lemma (requires 0 <= n /\ n <= 1000 /\ exact_or_absent ta /\ fits ta a)
                     (ensures (match pr.rounded m n a with
                               | Ok c -> fits (typing_rounded ta) c
                               | Error _ -> False))
}

(* ---- the join's algebra, as far as the proof needs it ---- *)

let fits_join_l (t u:typing) (c:cell) : Lemma (requires fits t c) (ensures fits (join t u) c) = ()

let fits_join_r (t u:typing) (c:cell) : Lemma (requires fits u c) (ensures fits (join t u) c) = ()

let join_assoc (a b c:typing) : Lemma (ensures join (join a b) c == join a (join b c)) = ()

(* The left fold is the join of the accumulator with the fold from `Absent`. *)
let rec fold_join_acc (acc:typing) (ts:list typing)
  : Lemma (ensures fold_join acc ts == join acc (fold_join Absent ts)) (decreases ts) =
  match ts with
  | [] -> ()
  | t :: rest ->
    fold_join_acc (join acc t) rest;
    fold_join_acc t rest;
    join_assoc acc t (fold_join Absent rest)

let join_all_cons (t:typing) (ts:list typing)
  : Lemma (ensures join_all (t :: ts) == join t (join_all ts)) =
  fold_join_acc t ts

let fits_of_cell (c:cell) : Lemma (ensures fits (of_cell c) c) = ()

(* A typed row answers a typed cell at every column it has. *)
let rec typed_at (cols:schema) (row:list cell) (n:string)
  : Lemma (requires row_typed cols row)
          (ensures (match assoc n cols, index_of n cols with
                    | Some ty, Some i ->
                      (match nth_opt row i with
                       | Some c -> fits (Of ty) c
                       | None -> False)
                    | None, None -> True
                    | _ -> False))
          (decreases cols) =
  match cols, row with
  | [], [] -> ()
  | (m, _) :: ct, _ :: rt -> if m = n then () else typed_at ct rt n

(* A never-null argument evaluates, when it evaluates, to a present cell. *)
let never_null_sound (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (x:col_expr)
  : Lemma (requires never_null x)
          (ensures (match eval_expr pr env cols row x with
                    | Ok c -> not (Null? c)
                    | Error _ -> True)) =
  match x with
  | Lit _ -> ()
  | IsNull a -> ()

(* `eval_args` over three arguments answers the three cells, one per argument. *)
#push-options "--fuel 4"
let eval_args_3 (pr:prims) (env:param_env) (cols:schema) (row:row_of (len cols)) (a0 a1 a2:col_expr)
  : Lemma (ensures (match eval_args pr env cols row [a0; a1; a2] with
                    | Ok [c0; c1; c2] ->
                      eval_expr pr env cols row a1 == Ok c1 /\ eval_expr pr env cols row a2 == Ok c2
                    | Ok _ -> False
                    | Error _ -> True)) = ()
#pop-options

(* THE THEOREM. *)
let rec verdict_sound (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (row:row_of (len cols)) (x:col_expr)
  : Lemma (requires expr_total cols x /\ row_typed cols row)
          (ensures (match eval_expr pr env cols row x with
                    | Ok c -> fits (typing_of cols x) c
                    | Error _ -> False))
          (decreases x) =
  match x with
  | Col n ->
    typed_at cols row n;
    (match index_of n cols with
     | Some i -> nth_opt_nth row i
     | None -> ())
  | Lit c -> fits_of_cell c
  | Param _ | Now _ | InParam _ _ -> ()
  | Binary op a b ->
    verdict_sound pr h env cols row a;
    verdict_sound pr h env cols row b;
    (match eval_expr pr env cols row a, eval_expr pr env cols row b with
     | Ok av, Ok bv -> h.binary_ok op (typing_of cols a) (typing_of cols b) av bv
     | _ -> ())
  | Not a -> verdict_sound pr h env cols row a
  | IsNull a -> verdict_sound pr h env cols row a
  | Coalesce xs -> sound_coalesce pr h env cols row xs
  | Case cases els ->
    sound_case pr h env cols row cases;
    verdict_sound pr h env cols row els;
    join_all_cons (typing_of cols els) (typings_thens cols cases);
    (match eval_case pr env cols row cases with
     | Some (Ok c) -> fits_join_r (typing_of cols els) (join_all (typings_thens cols cases)) c
     | Some (Error _) -> ()
     | None ->
       (match eval_expr pr env cols row els with
        | Ok c -> fits_join_l (typing_of cols els) (join_all (typings_thens cols cases)) c
        | Error _ -> ()))
  | Cast ty a ->
    verdict_sound pr h env cols row a;
    (match eval_expr pr env cols row a with
     | Ok c -> h.cast_ok ty (typing_of cols a) c
     | Error _ -> ())
  | InList a items ->
    verdict_sound pr h env cols row a;
    (match eval_expr pr env cols row a with
     | Ok Null -> ()
     | Ok sv -> sound_in pr h env cols row (typing_of cols a) sv false items
     | Error _ -> ())
  | ApplyFn fn args ->
    sound_args pr h env cols row args;
    (match eval_args pr env cols row args with
     | Ok cs ->
       (match fn, args with
        | Substr, [a0; a1; a2] ->
          eval_args_3 pr env cols row a0 a1 a2;
          never_null_sound pr env cols row a1;
          never_null_sound pr env cols row a2
        (* Phase 557: the literal-exponent typing is the general one where the verdict admits. *)
        | Pow, [b; Lit (Int n)] -> pow_lit_admitted n (typing_of cols b)
        | _ -> ());
       h.apply_ok fn (typings_of cols args) cs
     | Error _ -> ())
  | Quotient a b r ->
    verdict_sound pr h env cols row a;
    verdict_sound pr h env cols row b;
    (match r.r_scale, eval_expr pr env cols row a, eval_expr pr env cols row b with
     | SlotLit n, Ok av, Ok bv -> h.quotient_ok r.r_mode n (typing_of cols a) (typing_of cols b) av bv
     | _ -> ())
  | Rounded a r ->
    verdict_sound pr h env cols row a;
    (match r.r_scale, eval_expr pr env cols row a with
     | SlotLit n, Ok av -> h.rounded_ok r.r_mode n (typing_of cols a) av
     | _ -> ())
  | Convert _ _ -> ()
and sound_coalesce (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (row:row_of (len cols)) (xs:list col_expr)
  : Lemma (requires all_total cols xs /\ row_typed cols row)
          (ensures (match eval_coalesce pr env cols row xs with
                    | Ok c -> fits (join_all (typings_of cols xs)) c
                    | Error _ -> False))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
    verdict_sound pr h env cols row x;
    join_all_cons (typing_of cols x) (typings_of cols rest);
    (match eval_expr pr env cols row x with
     | Ok Null ->
       sound_coalesce pr h env cols row rest;
       (match eval_coalesce pr env cols row rest with
        | Ok c -> fits_join_r (typing_of cols x) (join_all (typings_of cols rest)) c
        | Error _ -> ())
     | Ok c -> fits_join_l (typing_of cols x) (join_all (typings_of cols rest)) c
     | Error _ -> ())
and sound_case (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (row:row_of (len cols)) (cases:list (col_expr & col_expr))
  : Lemma (requires all_total_cases cols cases /\ row_typed cols row)
          (ensures (match eval_case pr env cols row cases with
                    | None -> True
                    | Some (Ok c) -> fits (join_all (typings_thens cols cases)) c
                    | Some (Error _) -> False))
          (decreases cases) =
  match cases with
  | [] -> ()
  | (w, t) :: rest ->
    verdict_sound pr h env cols row w;
    join_all_cons (typing_of cols t) (typings_thens cols rest);
    (match eval_expr pr env cols row w with
     | Error _ -> ()
     | Ok (Bool true) ->
       verdict_sound pr h env cols row t;
       (match eval_expr pr env cols row t with
        | Ok c -> fits_join_l (typing_of cols t) (join_all (typings_thens cols rest)) c
        | Error _ -> ())
     | Ok _ ->
       sound_case pr h env cols row rest;
       (match eval_case pr env cols row rest with
        | Some (Ok c) -> fits_join_r (typing_of cols t) (join_all (typings_thens cols rest)) c
        | _ -> ()))
and sound_in (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (row:row_of (len cols))
  (ta:typing) (sv:cell) (saw_null:bool) (items:list col_expr)
  : Lemma (requires all_total cols items /\ all_comparable ta (typings_of cols items)
                    /\ fits ta sv /\ not (Null? sv) /\ row_typed cols row)
          (ensures (match eval_in pr env cols row sv saw_null items with
                    | Ok c -> fits (Of BoolType) c
                    | Error _ -> False))
          (decreases items) =
  match items with
  | [] -> ()
  | it :: rest ->
    verdict_sound pr h env cols row it;
    (match eval_expr pr env cols row it with
     | Error _ -> ()
     | Ok Null -> sound_in pr h env cols row ta sv true rest
     | Ok iv ->
       h.compare_ok ta (typing_of cols it) sv iv;
       (match pr.compare sv iv with
        | Some 0 -> ()
        | Some _ -> sound_in pr h env cols row ta sv saw_null rest
        | None -> ()))
and sound_args (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (row:row_of (len cols)) (args:list col_expr)
  : Lemma (requires all_total cols args /\ row_typed cols row)
          (ensures (match eval_args pr env cols row args with
                    | Ok cs -> cells_fit (typings_of cols args) cs
                    | Error _ -> False))
          (decreases args) =
  match args with
  | [] -> ()
  | a :: rest ->
    verdict_sound pr h env cols row a;
    (match eval_expr pr env cols row a with
     | Error _ -> ()
     | Ok _ -> sound_args pr h env cols row rest)

(* ---- the verdict lifted to the two steps that evaluate an expression ---- *)

(* A derive the verdict admits answers `Ok` over every typed frame. *)
let rec derive_total (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (x:col_expr)
  (rows:list (list cell){all_width (len cols) rows})
  : Lemma (requires expr_total cols x /\ rows_typed cols rows)
          (ensures Ok? (derive_cells pr env cols rows x)) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    verdict_sound pr h env cols r x;
    (match eval_expr pr env cols r x with
     | Ok _ -> derive_total pr h env cols x rest
     | Error _ -> ())

(* A filter the verdict admits answers `Ok` over every typed frame. *)
let rec filter_total (pr:prims) (h:admits pr) (env:param_env) (cols:schema) (p:col_expr)
  (rows:list (list cell){all_width (len cols) rows})
  : Lemma (requires expr_total cols p /\ rows_typed cols rows)
          (ensures Ok? (filter_rows pr env cols rows p)) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    verdict_sound pr h env cols r p;
    (match eval_expr pr env cols r p with
     | Ok (Bool true) -> filter_total pr h env cols p rest
     | Ok _ -> filter_total pr h env cols p rest
     | Error _ -> ())

(* F#: `Plan.isTotal` on the two expression-evaluating verbs: the step answers `Ok` on every
   typed frame of the schema. A derive is total only where its column's type is DECIDED (Phase
   338): one the cells type may refuse a float beside a decimal, and one refused statically always
   does. *)
let step_total (pr:prims) (h:admits pr) (other:other_fn) (env:param_env) (f:wframe) (t:transform)
  : Lemma (requires rows_typed f.cols f.rows
                    /\ (match t with
                        | Filter p -> expr_total f.cols p
                        | Derive _ x -> expr_total f.cols x /\ Decided? (derived_typing_of f.cols x)
                        | _ -> False))
          (ensures Ok? (eval_step pr other env f t)) =
  match t with
  | Filter p -> filter_total pr h env f.cols p f.rows
  | Derive _ x -> derive_total pr h env f.cols x f.rows

(* Phase 338's acceptance, in the model, widened by Phase 413: a derive whose column type an
   evaluation DECIDES — over the schema, or over the schema and the evaluation's params — gives the
   column the same type over any two frames of one schema — a full one, an empty one, an all-null
   one — wherever both answer `Ok`; the type reads no row. *)
let derive_type_rows_free (pr:prims) (env:param_env) (f g:wframe) (name:string) (x:col_expr)
  : Lemma (requires f.cols == g.cols /\ Decided? (derived_typing_in env f.cols x))
          (ensures (match eval_derive pr env f name x, eval_derive pr env g name x with
                    | Ok f', Ok g' -> f'.cols == g'.cols
                    | _ -> True)) = ()

(* THE COROLLARY. The planner's admission of `Filter p` ahead of `Derive name x` — the derive
   total by the verdict (its expression total and its column type decided), the filter closed over
   the schema less the derived name — preserves the driver's result over every typed frame. Phase
   338's statement; Phase 470 added a packing premise to the theorem and discharged it here from
   the verdict, and Phase 472 removed it again (the packing is a function of the cell alone). *)
let planner_reorder_sound (pr:prims) (h:admits pr) (other:other_fn) (env:param_env) (f:wframe)
  (name:string) (x p:col_expr)
  : Lemma (requires expr_total f.cols x
                    /\ Decided? (derived_typing_of f.cols x)
                    /\ rows_typed f.cols f.rows
                    /\ closed_not f.cols name (reads p))
          (ensures eval_uncounted pr other env [Derive name x; Filter p] f ==
                   eval_uncounted pr other env [Filter p; Derive name x] f) =
  derive_total pr h env f.cols x f.rows;
  derive_then_filter pr other env f name x p


(* ======================================================================================
   13. The unit check (Phase 429, `DECISIONS.md` D29) — `DataFrame.resolveUnits` clause for
       clause, over the unit algebra as a parameter; what it accepts carries the algebra's unit,
       what it refuses the algebra rejects, and a unitless pipeline is untouched by it.

   A column's unit is a fact of its FIELD (Phase 427), so the check is a static walk over the
   expression and the step's schema's units — `units` below: each column's name with the canonical
   TEXT of the unit it states, `None` where it states none. `None` is UNCONSTRAINED: a literal, a
   param, a `now`, a column that states no unit; it composes with anything. The walk answers the
   expression's unit and the expression with every `Convert` resolved into the cast and the
   multiplication that perform it, so the evaluator of section 3 meets no `Convert`
   (`resolved_convert_free`), and `eval_derive` / `eval_filter` evaluate what the walk hands them.

   THE ALGEBRA IS A PARAMETER (`unit_alg`), as the cell primitives are: `Unit.mul`, `Unit.div`,
   `Unit.dimensionless` and `Unit.conversionFactor` over canonical texts. Everything proved here
   holds for any algebra; that the one meant is Core's — with text equality unit equality (one
   product, one text) and `u_factor` `None` exactly between two dimensions — is the premise
   `pipeline-unit-algebra-is-core` names (`proofs.json`), held by Core's own `proofs/Unit.fst`
   (Phase 428) for the algebra and by `ProofOracleTests`' unit differential for the instantiation.

   What is proved: `resolved_convert_free` (an accepted expression evaluates convert-free),
   `unitless_unchanged` (over a schema stating no unit, a convert-free expression is accepted with
   no unit and UNCHANGED — the unitless pipeline's answer is what it was), `refused_is_rejected`
   (every refusal names two DIFFERENT units, and a refused conversion is one the algebra rejects),
   the rule lemmas `add_rule` / `mul_rule` / `div_rule` / `cast_rule` / `comparison_rule` /
   `convert_rule` (an accepted expression's unit is the algebra's derivation, constructor by
   constructor), and `agg_unit_keeps` / `agg_unit_count` (an aggregate keeps its column's unit;
   a count is dimensionless).
   ====================================================================================== *)

(* F#: the schema's units — `Field.Unit` rendered, by column. *)
type units = list (string & option string)

(* F#: the `Unit` module, over canonical texts. *)
noeq type unit_alg = {
  (* `Unit.mul`. *)
  u_mul    : string -> string -> string;
  (* `Unit.div`. *)
  u_div    : string -> string -> string;
  (* `Unit.render Unit.dimensionless`. *)
  u_one    : string;
  (* `Unit.conversionFactor source target`: `Some` the factor as the float literal's text the
     resolved expression multiplies by, `None` where the two are of different dimensions. *)
  u_factor : string -> string -> option string;
  (* Phase 557: `Unit.pow u n` (production's `unitPower`), `None` where an exponent would leave the
     algebra's range. *)
  u_pow    : string -> int -> option string;
}

(* Phase 557 — what a power the algebra cannot raise a unit to is refused against: the text names the
   refusal rather than a unit, and the node itself carries the exponent. *)
let power_range_text : string = "a power the algebra can carry"

(* Phase 557 — the first operand stating a unit OTHER than the dimensionless one: what a
   transcendental, or a power under an exponent that is not a literal int, refuses against `1`. *)
let rec first_dimensioned (one:string) (us:list (option string)) : Tot (option string) =
  match us with
  | [] -> None
  | Some u :: rest -> if u = one then first_dimensioned one rest else Some u
  | None :: rest -> first_dimensioned one rest

let rec first_dimensioned_not_one (one:string) (us:list (option string))
  : Lemma (ensures (match first_dimensioned one us with Some u -> u =!= one | None -> True)) =
  match us with
  | [] -> ()
  | _ :: rest -> first_dimensioned_not_one one rest

(* F#: `unitProduct` — an unconstrained factor contributes nothing. *)
let unit_product (alg:unit_alg) (a b:option string) : Tot (option string) =
  match a, b with
  | None, _ -> b
  | _, None -> a
  | Some x, Some y -> Some (alg.u_mul x y)

(* F#: `unitQuotient` — an unconstrained dividend is dimensionless over a stated divisor, an
   unconstrained divisor leaves the dividend's unit. *)
let unit_quotient (alg:unit_alg) (a b:option string) : Tot (option string) =
  match a, b with
  | None, None -> None
  | Some x, None -> Some x
  | None, Some y -> Some (alg.u_div alg.u_one y)
  | Some x, Some y -> Some (alg.u_div x y)

(* F#: `agree` — one unit among the stated ones: an unconstrained operand takes the other's, two
   stated units must be ONE unit (one text). *)
let agree (step:string) (at:col_expr) (a b:option string) : Tot (outcome (option string) eval_error) =
  match a, b with
  | None, _ -> Ok b
  | _, None -> Ok a
  | Some x, Some y -> if x = y then Ok (Some x) else Error (UnitMismatch step at x y)

(* F#: `agreeAll`. *)
let rec agree_all (step:string) (at:col_expr) (acc:option string) (us:list (option string))
  : Tot (outcome (option string) eval_error) (decreases us) =
  match us with
  | [] -> Ok acc
  | u :: rest ->
    (match agree step at acc u with
     | Ok acc' -> agree_all step at acc' rest
     | Error e -> Error e)

(* The first argument's unit (`Abs`, `Round`, `Floor`, `Ceil`). *)
let first_unit (us:list (option string)) : Tot (option string) =
  match us with
  | [] -> None
  | u :: _ -> u

let rec fsts (#a #b:Type0) (l:list (a & b)) : Tot (list a) (decreases l) =
  match l with
  | [] -> []
  | (x, _) :: rest -> x :: fsts rest

let rec snds (#a #b:Type0) (l:list (a & b)) : Tot (list b) (decreases l) =
  match l with
  | [] -> []
  | (_, y) :: rest -> y :: snds rest

(* F#: `aggregateUnit` — a count is dimensionless, every other aggregate keeps its source's unit. *)
let agg_unit (fn:agg_fn) (source:option string) : Tot (option string) =
  match fn with
  | Count | CountDistinct -> None
  | _ -> source

(* F#: `resolveUnitsIn step cols e`, clause for clause. The expression named by a mismatch is the
   node the two units met in, as written. *)
let rec resolve_units (alg:unit_alg) (step:string) (us:units) (x:col_expr)
  : Tot (outcome (option string & col_expr) eval_error) (decreases x) =
  match x with
  | Col n -> Ok ((match assoc n us with Some u -> u | None -> None), x)
  | Lit _ | Param _ | Now _ -> Ok (None, x)
  | Binary op a b ->
    (match resolve_units alg step us a with
     | Error e -> Error e
     | Ok (ua, a') ->
       (match resolve_units alg step us b with
        | Error e -> Error e
        | Ok (ub, b') ->
          let x' = Binary op a' b' in
          (match op with
           | Add | Sub ->
             (match agree step x ua ub with
              | Ok u -> Ok (u, x')
              | Error e -> Error e)
           | Mul -> Ok (unit_product alg ua ub, x')
           | Div -> Ok (unit_quotient alg ua ub, x')
           | Mod -> Ok (ua, x')
           | Eq | Ne | Lt | Le | Gt | Ge ->
             (match agree step x ua ub with
              | Ok _ -> Ok (None, x')
              | Error e -> Error e)
           | And | Or | Contains | StartsWith | EndsWith -> Ok (None, x'))))
  | Not a ->
    (match resolve_units alg step us a with
     | Ok (_, a') -> Ok (None, Not a')
     | Error e -> Error e)
  | IsNull a ->
    (match resolve_units alg step us a with
     | Ok (_, a') -> Ok (None, IsNull a')
     | Error e -> Error e)
  | InParam a n ->
    (match resolve_units alg step us a with
     | Ok (_, a') -> Ok (None, InParam a' n)
     | Error e -> Error e)
  | Coalesce xs ->
    (match resolve_list alg step us xs with
     | Error e -> Error e
     | Ok rs ->
       (match agree_all step x None (fsts rs) with
        | Ok u -> Ok (u, Coalesce (snds rs))
        | Error e -> Error e))
  | Case cases els ->
    (match resolve_cases alg step us cases with
     | Error e -> Error e
     | Ok cs ->
       (match resolve_units alg step us els with
        | Error e -> Error e
        | Ok (ue, els') ->
          (match agree_all step x ue (fsts cs) with
           | Ok u -> Ok (u, Case (snds cs) els')
           | Error e -> Error e)))
  | Cast ty a ->
    (match resolve_units alg step us a with
     | Ok (u, a') -> Ok (u, Cast ty a')
     | Error e -> Error e)
  | ApplyFn fn args ->
    (match resolve_list alg step us args with
     | Error e -> Error e
     | Ok rs ->
       let x' = ApplyFn fn (snds rs) in
       (match fn with
        | Abs | Round | Floor | Ceil -> Ok (first_unit (fsts rs), x')
        | Least | Greatest ->
          (match agree_all step x None (fsts rs) with
           | Ok u -> Ok (u, x')
           | Error e -> Error e)
        (* Phase 557 (D43): an integer-LITERAL exponent composes the unit through the algebra (to
           the power zero, unconstrained); any other power and the transcendentals take a
           dimensionless operand only, refused as a mismatch against `1`. An exponent product the
           algebra cannot carry is refused naming the power asked for. *)
        | Pow ->
          (match args, fsts rs with
           | [_; Lit (Int n)], [ub; _] ->
             (match ub with
              | None -> Ok (None, x')
              | Some u ->
                if n = 0 then Ok (None, x')
                else (match alg.u_pow u n with
                      | Some p -> Ok (Some p, x')
                      | None -> Error (UnitMismatch step x u power_range_text)))
           | _ ->
             (match first_dimensioned alg.u_one (fsts rs) with
              | None -> Ok (None, x')
              | Some u -> Error (UnitMismatch step x u alg.u_one)))
        | Exp | Ln | Log10 ->
          (match first_dimensioned alg.u_one (fsts rs) with
           | None -> Ok (None, x')
           | Some u -> Error (UnitMismatch step x u alg.u_one))
        | _ -> Ok (None, x')))
  | InList a items ->
    (match resolve_units alg step us a with
     | Error e -> Error e
     | Ok (ua, a') ->
       (match resolve_list alg step us items with
        | Error e -> Error e
        | Ok rs ->
          (match agree_all step x ua (fsts rs) with
           | Ok _ -> Ok (None, InList a' (snds rs))
           | Error e -> Error e)))
  | Quotient a b r ->
    (match resolve_units alg step us a with
     | Error e -> Error e
     | Ok (ua, a') ->
       (match resolve_units alg step us b with
        | Error e -> Error e
        | Ok (ub, b') -> Ok (unit_quotient alg ua ub, Quotient a' b' r)))
  | Rounded a r ->
    (match resolve_units alg step us a with
     | Ok (u, a') -> Ok (u, Rounded a' r)
     | Error e -> Error e)
  | Convert a target ->
    (match resolve_units alg step us a with
     | Error e -> Error e
     | Ok (ua, a') ->
       let as_float = Cast FloatType a' in
       (match ua with
        | None -> Ok (Some target, as_float)
        | Some source ->
          if source = target then Ok (Some target, as_float)
          else (match alg.u_factor source target with
                | Some k -> Ok (Some target, Binary Mul as_float (Lit (Float k)))
                | None -> Error (UnitMismatch step x source target))))
(* `many`: every expression in order, the first refusal. *)
and resolve_list (alg:unit_alg) (step:string) (us:units) (xs:list col_expr)
  : Tot (outcome (list (option string & col_expr)) eval_error) (decreases xs) =
  match xs with
  | [] -> Ok []
  | x :: rest ->
    (match resolve_units alg step us x with
     | Error e -> Error e
     | Ok r ->
       (match resolve_list alg step us rest with
        | Error e -> Error e
        | Ok rs -> Ok (r :: rs)))
(* A `Case`'s arms, pair by pair: the condition's unit is read and dropped, the branch's kept
   beside the resolved pair. *)
and resolve_cases (alg:unit_alg) (step:string) (us:units) (cases:list (col_expr & col_expr))
  : Tot (outcome (list (option string & (col_expr & col_expr))) eval_error) (decreases cases) =
  match cases with
  | [] -> Ok []
  | (w, t) :: rest ->
    (match resolve_units alg step us w with
     | Error e -> Error e
     | Ok (_, w') ->
       (match resolve_units alg step us t with
        | Error e -> Error e
        | Ok (ut, t') ->
          (match resolve_cases alg step us rest with
           | Error e -> Error e
           | Ok cs -> Ok ((ut, (w', t')) :: cs))))

(* ---- 13.1 An accepted expression evaluates convert-free ---- *)

let rec convert_free (x:col_expr) : Tot bool (decreases x) =
  match x with
  | Convert _ _ -> false
  | Col _ | Lit _ | Param _ | Now _ -> true
  | Binary _ a b | Quotient a b _ -> convert_free a && convert_free b
  | Not a | IsNull a | InParam a _ | Cast _ a | Rounded a _ -> convert_free a
  | Coalesce xs | ApplyFn _ xs -> convert_free_list xs
  | InList a items -> convert_free a && convert_free_list items
  | Case cases els -> convert_free_cases cases && convert_free els
and convert_free_list (xs:list col_expr) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> convert_free x && convert_free_list rest
and convert_free_cases (cases:list (col_expr & col_expr)) : Tot bool (decreases cases) =
  match cases with
  | [] -> true
  | (w, t) :: rest -> convert_free w && convert_free t && convert_free_cases rest

let rec resolved_convert_free (alg:unit_alg) (step:string) (us:units) (x:col_expr)
  : Lemma (ensures (match resolve_units alg step us x with
                    | Ok (_, x') -> convert_free x'
                    | Error _ -> True))
          (decreases x) =
  match x with
  | Col _ | Lit _ | Param _ | Now _ -> ()
  | Binary _ a b | Quotient a b _ ->
    resolved_convert_free alg step us a; resolved_convert_free alg step us b
  | Not a | IsNull a | InParam a _ | Cast _ a | Rounded a _ | Convert a _ ->
    resolved_convert_free alg step us a
  | Coalesce xs | ApplyFn _ xs -> resolved_list_convert_free alg step us xs
  | InList a items ->
    resolved_convert_free alg step us a; resolved_list_convert_free alg step us items
  | Case cases els ->
    resolved_cases_convert_free alg step us cases; resolved_convert_free alg step us els
and resolved_list_convert_free (alg:unit_alg) (step:string) (us:units) (xs:list col_expr)
  : Lemma (ensures (match resolve_list alg step us xs with
                    | Ok rs -> convert_free_list (snds rs)
                    | Error _ -> True))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> resolved_convert_free alg step us x; resolved_list_convert_free alg step us rest
and resolved_cases_convert_free (alg:unit_alg) (step:string) (us:units) (cases:list (col_expr & col_expr))
  : Lemma (ensures (match resolve_cases alg step us cases with
                    | Ok cs -> convert_free_cases (snds cs)
                    | Error _ -> True))
          (decreases cases) =
  match cases with
  | [] -> ()
  | (w, t) :: rest ->
    resolved_convert_free alg step us w;
    resolved_convert_free alg step us t;
    resolved_cases_convert_free alg step us rest

(* ---- 13.2 A unitless pipeline is unchanged ---- *)

(* A schema stating no unit anywhere. *)
let rec unitless (us:units) : Tot bool =
  match us with
  | [] -> true
  | (_, None) :: rest -> unitless rest
  | (_, Some _) :: _ -> false

let rec assoc_unitless (n:string) (us:units)
  : Lemma (requires unitless us)
          (ensures (match assoc n us with Some u -> u == None | None -> True)) =
  match us with
  | [] -> ()
  | (m, _) :: rest -> if m = n then () else assoc_unitless n rest

(* Every expression paired with no unit — what `resolve_list` answers over a unitless schema. *)
let rec nones (xs:list col_expr) : Tot (list (option string & col_expr)) =
  match xs with
  | [] -> []
  | x :: rest -> (None, x) :: nones rest

let rec nones_cases (cases:list (col_expr & col_expr)) : Tot (list (option string & (col_expr & col_expr))) =
  match cases with
  | [] -> []
  | c :: rest -> (None, c) :: nones_cases rest

let rec snds_nones (xs:list col_expr) : Lemma (ensures snds (nones xs) == xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> snds_nones rest

let rec snds_nones_cases (cases:list (col_expr & col_expr)) : Lemma (ensures snds (nones_cases cases) == cases) =
  match cases with
  | [] -> ()
  | _ :: rest -> snds_nones_cases rest

let rec agree_all_nones (step:string) (at:col_expr) (acc:option string) (xs:list col_expr)
  : Lemma (ensures agree_all step at acc (fsts (nones xs)) == Ok acc) =
  match xs with
  | [] -> ()
  | _ :: rest -> agree_all_nones step at acc rest

let rec agree_all_nones_cases (step:string) (at:col_expr) (acc:option string) (cases:list (col_expr & col_expr))
  : Lemma (ensures agree_all step at acc (fsts (nones_cases cases)) == Ok acc) =
  match cases with
  | [] -> ()
  | _ :: rest -> agree_all_nones_cases step at acc rest

let first_unit_nones (xs:list col_expr) : Lemma (ensures first_unit (fsts (nones xs)) == None) =
  match xs with
  | [] -> ()
  | _ :: _ -> ()

(* Phase 557: over operands stating no unit, no operand is dimensioned. *)
let rec first_dimensioned_nones (one:string) (xs:list col_expr)
  : Lemma (ensures first_dimensioned one (fsts (nones xs)) == None) =
  match xs with
  | [] -> ()
  | _ :: rest -> first_dimensioned_nones one rest

(* THE THEOREM: over a schema that states no unit, a convert-free expression is accepted, carries
   no unit, and is handed to the evaluator exactly as written — so every step of a unitless
   pipeline evaluates what it evaluated before the check existed. *)
let rec unitless_unchanged (alg:unit_alg) (step:string) (us:units) (x:col_expr)
  : Lemma (requires unitless us /\ convert_free x)
          (ensures resolve_units alg step us x == Ok (None, x))
          (decreases x) =
  match x with
  | Col n -> assoc_unitless n us
  | Lit _ | Param _ | Now _ -> ()
  | Binary _ a b | Quotient a b _ ->
    unitless_unchanged alg step us a; unitless_unchanged alg step us b
  | Not a | IsNull a | InParam a _ | Cast _ a | Rounded a _ -> unitless_unchanged alg step us a
  | Coalesce xs ->
    unitless_list_unchanged alg step us xs; snds_nones xs; agree_all_nones step x None xs
  | ApplyFn fn xs ->
    unitless_list_unchanged alg step us xs; snds_nones xs;
    agree_all_nones step x None xs; first_unit_nones xs; first_dimensioned_nones alg.u_one xs
  | InList a items ->
    unitless_unchanged alg step us a; unitless_list_unchanged alg step us items;
    snds_nones items; agree_all_nones step x None items
  | Case cases els ->
    unitless_cases_unchanged alg step us cases; unitless_unchanged alg step us els;
    snds_nones_cases cases; agree_all_nones_cases step x None cases
and unitless_list_unchanged (alg:unit_alg) (step:string) (us:units) (xs:list col_expr)
  : Lemma (requires unitless us /\ convert_free_list xs)
          (ensures resolve_list alg step us xs == Ok (nones xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> unitless_unchanged alg step us x; unitless_list_unchanged alg step us rest
and unitless_cases_unchanged (alg:unit_alg) (step:string) (us:units) (cases:list (col_expr & col_expr))
  : Lemma (requires unitless us /\ convert_free_cases cases)
          (ensures resolve_cases alg step us cases == Ok (nones_cases cases))
          (decreases cases) =
  match cases with
  | [] -> ()
  | (w, t) :: rest ->
    unitless_unchanged alg step us w; unitless_unchanged alg step us t;
    unitless_cases_unchanged alg step us rest

(* The step form — production's `evalFilter` / `evalDerive` shape: resolve over the schema's units,
   then the evaluator of section 4 over the resolved expression; every other verb is untouched. *)
let checked_step (alg:unit_alg) (us:units) (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (t:transform)
  : Tot (outcome wframe eval_error) =
  match t with
  | Filter p ->
    (match resolve_units alg "filter" us p with
     | Ok (_, p') -> eval_step pr other env f (Filter p')
     | Error e -> Error e)
  | Derive name x ->
    (match resolve_units alg ("derive '" ^ name ^ "'") us x with
     | Ok (_, x') -> eval_step pr other env f (Derive name x')
     | Error e -> Error e)
  | _ -> eval_step pr other env f t

(* A step that names no conversion. *)
let step_convert_free (t:transform) : Tot bool =
  match t with
  | Filter p -> convert_free p
  | Derive _ x -> convert_free x
  | _ -> true

(* THE COROLLARY: over a schema stating no unit, a step naming no conversion evaluates exactly as it
   did before the check — the unitless pipeline's answer is unchanged, step by step. *)
let checked_step_unitless (alg:unit_alg) (us:units) (pr:prims) (other:other_fn) (env:param_env) (f:wframe) (t:transform)
  : Lemma (requires unitless us /\ step_convert_free t)
          (ensures checked_step alg us pr other env f t == eval_step pr other env f t) =
  match t with
  | Filter p -> unitless_unchanged alg "filter" us p
  | Derive name x -> unitless_unchanged alg ("derive '" ^ name ^ "'") us x
  | _ -> ()

(* ---- 13.3 Every refusal is one the algebra rejects ---- *)

(* A refusal names two DIFFERENT units at the node they met in; a refused conversion names its
   source and its target, and the algebra has no factor between them. *)
(* Phase 557: the one node whose refusal names no second unit — a power under a literal int
   exponent, refused because the algebra cannot raise the base's unit to it. *)
let is_pow_lit (at:col_expr) : Tot bool =
  match at with
  | ApplyFn Pow [_; Lit (Int _)] -> true
  | _ -> false

noextract
let rejected (alg:unit_alg) (e:eval_error) : Tot prop =
  match e with
  | UnitMismatch _ at l r ->
    (match at with
     | Convert _ t -> l =!= r /\ t == r /\ alg.u_factor l r == None
     (* Phase 557: a power the algebra cannot raise the unit to, named with the power asked for. *)
     | ApplyFn Pow [_; Lit (Int n)] -> alg.u_pow l n == None
     | _ -> l =!= r)
  | _ -> False

let agree_rejected (alg:unit_alg) (step:string) (at:col_expr) (a b:option string)
  : Lemma (requires ~(Convert? at) /\ not (is_pow_lit at))
          (ensures (match agree step at a b with Error e -> rejected alg e | Ok _ -> True)) = ()

let rec agree_all_rejected (alg:unit_alg) (step:string) (at:col_expr) (acc:option string) (us:list (option string))
  : Lemma (requires ~(Convert? at) /\ not (is_pow_lit at))
          (ensures (match agree_all step at acc us with Error e -> rejected alg e | Ok _ -> True))
          (decreases us) =
  match us with
  | [] -> ()
  | u :: rest ->
    agree_rejected alg step at acc u;
    (match agree step at acc u with
     | Ok acc' -> agree_all_rejected alg step at acc' rest
     | Error _ -> ())

(* Phase 557: the power rules match a two-element argument list, three constructors deep. *)
#push-options "--ifuel 4"
let rec refused_is_rejected (alg:unit_alg) (step:string) (us:units) (x:col_expr)
  : Lemma (ensures (match resolve_units alg step us x with
                    | Error e -> rejected alg e
                    | Ok _ -> True))
          (decreases x) =
  match x with
  | Col _ | Lit _ | Param _ | Now _ -> ()
  | Binary _ a b ->
    refused_is_rejected alg step us a; refused_is_rejected alg step us b;
    (match resolve_units alg step us a, resolve_units alg step us b with
     | Ok (ua, _), Ok (ub, _) -> agree_rejected alg step x ua ub
     | _ -> ())
  | Quotient a b _ -> refused_is_rejected alg step us a; refused_is_rejected alg step us b
  | Not a | IsNull a | InParam a _ | Cast _ a | Rounded a _ -> refused_is_rejected alg step us a
  | Coalesce xs ->
    refused_list_is_rejected alg step us xs;
    (match resolve_list alg step us xs with
     | Ok rs -> agree_all_rejected alg step x None (fsts rs)
     | Error _ -> ())
  | ApplyFn fn xs ->
    refused_list_is_rejected alg step us xs;
    (match resolve_list alg step us xs with
     | Ok rs ->
       (match fn with
        | Least | Greatest -> agree_all_rejected alg step x None (fsts rs)
        (* Phase 557: a dimensioned operand refused against `1` names two different units; a
           power the algebra cannot raise is the predicate's own clause. *)
        | Pow | Exp | Ln | Log10 -> first_dimensioned_not_one alg.u_one (fsts rs)
        | _ -> ())
     | Error _ -> ())
  | InList a items ->
    refused_is_rejected alg step us a; refused_list_is_rejected alg step us items;
    (match resolve_units alg step us a, resolve_list alg step us items with
     | Ok (ua, _), Ok rs -> agree_all_rejected alg step x ua (fsts rs)
     | _ -> ())
  | Case cases els ->
    refused_cases_is_rejected alg step us cases; refused_is_rejected alg step us els;
    (match resolve_cases alg step us cases, resolve_units alg step us els with
     | Ok cs, Ok (ue, _) -> agree_all_rejected alg step x ue (fsts cs)
     | _ -> ())
  | Convert a _ -> refused_is_rejected alg step us a
and refused_list_is_rejected (alg:unit_alg) (step:string) (us:units) (xs:list col_expr)
  : Lemma (ensures (match resolve_list alg step us xs with
                    | Error e -> rejected alg e
                    | Ok _ -> True))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> refused_is_rejected alg step us x; refused_list_is_rejected alg step us rest
and refused_cases_is_rejected (alg:unit_alg) (step:string) (us:units) (cases:list (col_expr & col_expr))
  : Lemma (ensures (match resolve_cases alg step us cases with
                    | Error e -> rejected alg e
                    | Ok _ -> True))
          (decreases cases) =
  match cases with
  | [] -> ()
  | (w, t) :: rest ->
    refused_is_rejected alg step us w; refused_is_rejected alg step us t;
    refused_cases_is_rejected alg step us rest

#pop-options

(* ---- 13.4 An accepted expression's unit is the algebra's derivation, constructor by constructor ---- *)

let add_rule (alg:unit_alg) (step:string) (us:units) (op:bin_op{op = Add \/ op = Sub}) (a b:col_expr)
  : Lemma (ensures (match resolve_units alg step us a, resolve_units alg step us b with
                    | Ok (ua, a'), Ok (ub, b') ->
                      (match agree step (Binary op a b) ua ub with
                       | Ok u -> resolve_units alg step us (Binary op a b) == Ok (u, Binary op a' b')
                       | Error e -> resolve_units alg step us (Binary op a b) == Error e)
                    | _ -> True)) = ()

let mul_rule (alg:unit_alg) (step:string) (us:units) (a b:col_expr)
  : Lemma (ensures (match resolve_units alg step us a, resolve_units alg step us b with
                    | Ok (ua, a'), Ok (ub, b') ->
                      resolve_units alg step us (Binary Mul a b) == Ok (unit_product alg ua ub, Binary Mul a' b')
                    | _ -> True)) = ()

let div_rule (alg:unit_alg) (step:string) (us:units) (a b:col_expr)
  : Lemma (ensures (match resolve_units alg step us a, resolve_units alg step us b with
                    | Ok (ua, a'), Ok (ub, b') ->
                      resolve_units alg step us (Binary Div a b) == Ok (unit_quotient alg ua ub, Binary Div a' b')
                    | _ -> True)) = ()

let cast_rule (alg:unit_alg) (step:string) (us:units) (ty:column_type) (a:col_expr)
  : Lemma (ensures (match resolve_units alg step us a with
                    | Ok (ua, a') -> resolve_units alg step us (Cast ty a) == Ok (ua, Cast ty a')
                    | Error e -> resolve_units alg step us (Cast ty a) == Error e)) = ()

let comparison_rule (alg:unit_alg) (step:string) (us:units)
  (op:bin_op{op = Eq \/ op = Ne \/ op = Lt \/ op = Le \/ op = Gt \/ op = Ge}) (a b:col_expr)
  : Lemma (ensures (match resolve_units alg step us a, resolve_units alg step us b with
                    | Ok (ua, a'), Ok (ub, b') ->
                      (match agree step (Binary op a b) ua ub with
                       | Ok _ -> resolve_units alg step us (Binary op a b) == Ok (None, Binary op a' b')
                       | Error e -> resolve_units alg step us (Binary op a b) == Error e)
                    | _ -> True)) = ()

(* A conversion: a TAG over an unconstrained operand, the identity over its own unit, the factor
   between two units of one dimension, and the mismatch otherwise. *)
let convert_rule (alg:unit_alg) (step:string) (us:units) (a:col_expr) (target:string)
  : Lemma (ensures (match resolve_units alg step us a with
                    | Ok (None, a') ->
                      resolve_units alg step us (Convert a target) == Ok (Some target, Cast FloatType a')
                    | Ok (Some source, a') ->
                      (if source = target
                       then resolve_units alg step us (Convert a target) == Ok (Some target, Cast FloatType a')
                       else (match alg.u_factor source target with
                             | Some k ->
                               resolve_units alg step us (Convert a target)
                               == Ok (Some target, Binary Mul (Cast FloatType a') (Lit (Float k)))
                             | None ->
                               resolve_units alg step us (Convert a target)
                               == Error (UnitMismatch step (Convert a target) source target)))
                    | Error e -> resolve_units alg step us (Convert a target) == Error e)) = ()

(* An aggregate keeps its column's unit; a count carries none. *)
let agg_unit_keeps (fn:agg_fn{fn <> Count /\ fn <> CountDistinct}) (source:option string)
  : Lemma (ensures agg_unit fn source == source) = ()

let agg_unit_count (fn:agg_fn{fn = Count \/ fn = CountDistinct}) (source:option string)
  : Lemma (ensures agg_unit fn source == None) = ()

(* ======================================================================================
   14. The power functions (Phase 557, `DECISIONS.md` D43; Phase 594, D54) — `DataFrame.powInt`
       clause for clause over an abstract multiply, the special-value tables `Elementary.powTable`,
       `expTable` and `lnTable` concretely over a classification of the float, and the computed arm —
       since Phase 594 the PINNED routines `Elementary.pow` / `exp` / `ln` / `log10` (D52), until then
       the host's own library — as UNINTERPRETED functions the tables answer before.

   WHAT IS AND IS NOT CLAIMED. A float is the opaque carrier it is everywhere in this model, and its
   arithmetic is a PARAMETER (`fp`), as the cell primitives are: a multiply, a reciprocal and the
   one. Nothing here proves a fact about IEEE-754. That a single multiply and a single divide round
   the same way on every conformant host is the premise `pipeline-ieee-multiply-is-host-independent`
   names (`proofs.json`); what the theorems add is that the routine's bits are a function of THAT
   MULTIPLY AND THE EXPONENT ALONE — the product tree is fixed by the exponent (`pow_int_zero` to
   `pow_int_four`, `pow_int_neg`), and for exponents up to three it is the repeated-multiplication
   spelling's tree up to one commuted multiply (`pow_int_is_fold_to_three`, conditional on the
   multiply commuting, which IEEE-754's does). From four the squaring tree is a DIFFERENT tree
   from the left fold's, and no equality is claimed: the pinned routine is what every host runs.

   The routines are not modelled: `pow_float`, `exp_float` and `log_float` take the computed arm as a
   parameter and reach it exactly where the table does not answer. The theorems
   `pow_table_before_host`, `exp_table_before_host` and `log_table_before_host` say that two hosts
   whose routines differ ARBITRARILY answer the same cell on every input the table decides — so every
   special value is byte-identical across hosts by construction. `pow_float_pinned`,
   `exp_float_pinned` and `log_float_pinned` say the rest: two hosts whose routines agree at an input
   answer the same cell there. That every transcribing host's routine agrees with every other's at
   every input is the premise `elementary-functions-pinned-by-transcription` (`proofs.json`, Phase
   593), which the elementary vectors hold byte for byte; with it, the four functions are
   byte-identical across hosts on every input (D54), and D43's 2 ulp bound no longer describes them. *)

(* The float arithmetic the routine runs on. *)
noeq type fp = {
  (* The host's IEEE-754 multiply. *)
  f_mul   : string -> string -> string;
  (* `1.0 / x`. *)
  f_recip : string -> string;
  (* `1.0`. *)
  f_one   : string;
}

(* F#: `powInt`'s `go` — the accumulator `None` until the first set bit, so a power takes exactly
   the multiplies its bits name; `k` is the exponent's magnitude, which the F# loop halves as an
   `int64`. *)
let rec pow_go (a:fp) (acc:option string) (b:string) (k:nat) : Tot string (decreases k) =
  let acc' = if k % 2 = 1 then Some (match acc with Some v -> a.f_mul v b | None -> b) else acc in
  let k' = k / 2 in
  if k' = 0 then (match acc' with Some v -> v | None -> a.f_one)
  else pow_go a acc' (a.f_mul b b) k'

(* F#: `powInt`. *)
let pow_int (a:fp) (x:string) (n:int) : Tot string =
  if n = 0 then a.f_one
  else if n > 0 then pow_go a None x n
  else a.f_recip (pow_go a None x (-n))

(* The repeated-multiplication spelling, `((x * x) * x) * ...`: the left fold a consumer writes by
   hand with `Mul`. *)
let rec pow_fold (a:fp) (x:string) (n:nat) : Tot string (decreases n) =
  if n = 0 then a.f_one
  else if n = 1 then x
  else a.f_mul (pow_fold a x (n - 1)) x

(* ---- 14.1 The product tree, exponent by exponent ---- *)

#push-options "--fuel 8 --ifuel 2"

let pow_int_zero (a:fp) (x:string) : Lemma (ensures pow_int a x 0 == a.f_one) = ()

let pow_int_one (a:fp) (x:string) : Lemma (ensures pow_int a x 1 == x) = ()

let pow_int_two (a:fp) (x:string) : Lemma (ensures pow_int a x 2 == a.f_mul x x) = ()

let pow_int_three (a:fp) (x:string) : Lemma (ensures pow_int a x 3 == a.f_mul x (a.f_mul x x)) = ()

let pow_int_four (a:fp) (x:string)
  : Lemma (ensures pow_int a x 4 == a.f_mul (a.f_mul x x) (a.f_mul x x)) = ()

(* A negative exponent is one reciprocal of the positive power. *)
let pow_int_neg (a:fp) (x:string) (n:int{n < 0})
  : Lemma (ensures pow_int a x n == a.f_recip (pow_int a x (-n))) = ()

(* Up to the cube, the routine's tree is the left fold's up to one commuted multiply: the law the
   transform vectors assert bit for bit, conditional on the multiply commuting (IEEE-754's does). *)
let pow_int_is_fold_to_three (a:fp) (x:string) (n:nat{n <= 3})
  : Lemma (requires forall u v. a.f_mul u v == a.f_mul v u)
          (ensures pow_int a x n == pow_fold a x n) = ()

#pop-options

(* ---- 14.2 The special-value tables, and the host behind them ---- *)

(* What the tables read off a float carrier. F#: `Double.IsNaN`, `= 0.0` (both zeros), `= 1.0`,
   `= -1.0`, `< 0.0`, `Double.IsInfinity`, and `y = floor y`. The classification is a parameter
   (`classify` below): the model does not read a carrier. *)
type fclass = {
  c_nan     : bool;
  c_zero    : bool;
  c_one     : bool;
  c_neg_one : bool;
  c_neg     : bool;
  c_inf     : bool;
  c_int     : bool;
}

(* F#: `Elementary.powTable`'s verdict (`SpecialValue`): `NaN`, `Value 1.0`, `Undefined`, `Compute`. *)
type pow_special =
  | PNaN
  | POne
  | PNull
  | PHost

(* F#: `Elementary.powTable`, test for test in the same order. *)
let pow_table (x y:fclass) : Tot pow_special =
  if x.c_nan || y.c_nan then PNaN
  else if y.c_zero || x.c_one then POne
  else if x.c_zero && y.c_neg then PNull
  else if x.c_neg_one && y.c_inf then POne
  else if x.c_neg && not x.c_inf && not y.c_inf && not y.c_int then PNull
  else PHost

(* F#: `DataFrame.powFloat` — the table, then the pinned routine, which is a PARAMETER. `None` is the
   `Null` cell. *)
let pow_float (host:string -> string -> string) (classify:string -> fclass) (nan one:string) (x y:string)
  : Tot (option string) =
  match pow_table (classify x) (classify y) with
  | PNaN -> Some nan
  | POne -> Some one
  | PNull -> None
  | PHost -> Some (host x y)

(* Two hosts whose `pow` differ arbitrarily answer the same cell on every input the table decides. *)
let pow_table_before_host (h1 h2:string -> string -> string) (classify:string -> fclass) (nan one:string) (x y:string)
  : Lemma (requires pow_table (classify x) (classify y) <> PHost)
          (ensures pow_float h1 classify nan one x y == pow_float h2 classify nan one x y) = ()

(* A NaN operand never reaches the host and answers the one NaN; a zero exponent and a base of one
   answer `1`; a zero base under a negative exponent, and a finite negative base under a finite
   non-integer exponent that the earlier rows did not take, answer `Null`. *)
let pow_table_nan (x y:fclass) : Lemma (requires x.c_nan \/ y.c_nan) (ensures pow_table x y == PNaN) = ()

let pow_table_one (x y:fclass)
  : Lemma (requires ~x.c_nan /\ ~y.c_nan /\ (y.c_zero \/ x.c_one)) (ensures pow_table x y == POne) = ()

let pow_table_zero_base (x y:fclass)
  : Lemma (requires ~x.c_nan /\ ~y.c_nan /\ ~y.c_zero /\ ~x.c_one /\ x.c_zero /\ y.c_neg)
          (ensures pow_table x y == PNull) = ()

let pow_table_negative_base (x y:fclass)
  : Lemma (requires ~x.c_nan /\ ~y.c_nan /\ ~y.c_zero /\ ~x.c_one /\ ~(x.c_zero /\ y.c_neg)
                    /\ ~(x.c_neg_one /\ y.c_inf) /\ x.c_neg /\ ~x.c_inf /\ ~y.c_inf /\ ~y.c_int)
          (ensures pow_table x y == PNull) = ()

(* F#: `Elementary.expTable`, read by `DataFrame.expCell` — a NaN, above the natural log of the largest
   double, below the natural log of half the smallest subnormal. *)
type eclass = { e_nan : bool; e_over : bool; e_under : bool }

type exp_special =
  | EInput
  | EInf
  | EZero
  | EHost

let exp_table (x:eclass) : Tot exp_special =
  if x.e_nan then EInput
  else if x.e_over then EInf
  else if x.e_under then EZero
  else EHost

let exp_float (host:string -> string) (classify:string -> eclass) (inf zero:string) (x:string) : Tot string =
  match exp_table (classify x) with
  | EInput -> x
  | EInf -> inf
  | EZero -> zero
  | EHost -> host x

let exp_table_before_host (h1 h2:string -> string) (classify:string -> eclass) (inf zero:string) (x:string)
  : Lemma (requires exp_table (classify x) <> EHost)
          (ensures exp_float h1 classify inf zero x == exp_float h2 classify inf zero x) = ()

(* F#: `Elementary.lnTable`, read by `DataFrame.logCell` — a NaN, zero and below, one, positive
   infinity. *)
type lclass = { l_nan : bool; l_nonpos : bool; l_one : bool; l_pinf : bool }

type log_special =
  | LInput
  | LNull
  | LZero
  | LInf
  | LHost

let log_table (x:lclass) : Tot log_special =
  if x.l_nan then LInput
  else if x.l_nonpos then LNull
  else if x.l_one then LZero
  else if x.l_pinf then LInf
  else LHost

let log_float (host:string -> string) (classify:string -> lclass) (zero:string) (x:string) : Tot (option string) =
  match log_table (classify x) with
  | LInput -> Some x
  | LNull -> None
  | LZero -> Some zero
  | LInf -> Some x
  | LHost -> Some (host x)

let log_table_before_host (h1 h2:string -> string) (classify:string -> lclass) (zero:string) (x:string)
  : Lemma (requires log_table (classify x) <> LHost)
          (ensures log_float h1 classify zero x == log_float h2 classify zero x) = ()

(* ---- 14.3 The computed arm is the pinned routine (Phase 594, D54) ---- *)

(* Two hosts whose routines agree at an input answer the same cell there. With the table lemmas
   above, and the premise `elementary-functions-pinned-by-transcription` that every transcribing
   host's routine is the same function, a float `Pow`, `Exp`, `Ln` and `Log10` answer the same cell on
   every host at every input. *)
let pow_float_pinned (r1 r2:string -> string -> string) (classify:string -> fclass) (nan one:string) (x y:string)
  : Lemma (requires r1 x y == r2 x y)
          (ensures pow_float r1 classify nan one x y == pow_float r2 classify nan one x y) = ()

let exp_float_pinned (r1 r2:string -> string) (classify:string -> eclass) (inf zero:string) (x:string)
  : Lemma (requires r1 x == r2 x)
          (ensures exp_float r1 classify inf zero x == exp_float r2 classify inf zero x) = ()

let log_float_pinned (r1 r2:string -> string) (classify:string -> lclass) (zero:string) (x:string)
  : Lemma (requires r1 x == r2 x)
          (ensures log_float r1 classify zero x == log_float r2 classify zero x) = ()
