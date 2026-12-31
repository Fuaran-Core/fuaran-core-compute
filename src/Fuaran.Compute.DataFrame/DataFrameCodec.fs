namespace Fuaran.Compute

open Fuaran.Core
// This namespace again, last: the files before this one declare names the opens above also carry (an
// `EvalError` case is a `QueryError` one where a host compiles the substrate's sources beside these), and a
// declaration took precedence over an open while the two shared one file (Phase 736, `D736.1`).
open Fuaran.Compute

// The canonical wire codec for the `Transform` + `ColExpr` trees and the one wire read every decoder in this assembly
// starts from. Moved out of `DataFrame.fs` unchanged by Phase 736 (`D736.1`); after it in the compile order, because
// the codec reads the evaluator's pinned tags (`DataFrame.aggFnTag`, ...), and before `WorkerPool.fs`, whose
// hand-off carries its step on this wire.

/// Reading a wire text into the JSON model with a refusal in the codecs' `ColumnError` envelope —
/// the one read every decoder in this assembly starts from. It reads under `ReadOptions.strict` and
/// projects the refusal exactly as the substrate's column codec does: malformed text is `NotJson`
/// carrying the parser's classified error, and the depth cap, the one breach a strict read meets,
/// keeps its `NotJson` spelling (`MaxDepthExceeded` at the container's position), so no refusal a
/// caller reads moved when the substrate's reader began reporting the cap as a breach.
module internal WireText =

    let read (text: string) : Result<JVal, ColumnError> =
        match Json.read ReadOptions.strict text with
        | Ok v -> Ok v
        | Error(JsonRefusal.Malformed e) -> Error(NotJson e)
        | Error(JsonRefusal.LimitExceeded b) when b.Limit = JsonLimit.Depth ->
            Error(
                NotJson
                    { Kind = MaxDepthExceeded
                      Position = b.Position
                      Message = "max nesting depth " + string b.Declared + " exceeded" }
            )
        | Error r -> Error(MalformedShape (DecodeError.ofJsonRefusal r).Message)

/// The canonical wire codec for the `Transform` + `ColExpr` trees — `"kind"`-tagged objects (the
/// `Fuaran.Core` envelope discipline), reusing `ColumnCodec` for embedded `DataSource` operands and
/// the `Wire` canonical-float rules for literals. Decode is `Result`-typed with the same six-code
/// `ColumnError` envelope (a `Transform` wire is a columnar-strand wire). Fable-clean.
module DataFrameCodec =

    let private aggFnTag = DataFrame.aggFnTag

    let private aggFnOf =
        function
        | "sum" -> Some Sum
        | "mean" -> Some Mean
        | "min" -> Some Min
        | "max" -> Some Max
        | "count" -> Some Count
        | "median" -> Some Median
        | "stddev" -> Some StdDev
        | "first" -> Some First
        | "last" -> Some Last
        | "countDistinct" -> Some CountDistinct
        | "weightedSum" -> Some WeightedSum
        | "weightedMean" -> Some WeightedMean
        | "weightedVariance" -> Some WeightedVariance
        | "effectiveN" -> Some EffectiveN
        // Phase 92 alias — the SQL prior; canonical encode stays "mean".
        | "avg" -> Some Mean
        | _ -> None

    let private joinTag =
        function
        | Inner -> "inner"
        | Left -> "left"
        | Right -> "right"
        | Outer -> "outer"
        | Semi -> "semi"
        | Anti -> "anti"

    let private joinOf =
        function
        | "inner" -> Some Inner
        | "left" -> Some Left
        | "right" -> Some Right
        | "outer" -> Some Outer
        | "semi" -> Some Semi
        | "anti" -> Some Anti
        | _ -> None

    let private windowTag =
        function
        | RowNumber -> "rowNumber"
        // Deprecated `Rank` (Phase 414, D24) keeps its own tag, so a document holding it re-encodes
        // byte for byte; a new pipeline that writes `DenseRank` encodes `"denseRank"`.
        | Rank -> "rank"
        | Lag -> "lag"
        | Lead -> "lead"
        | CumulSum -> "cumulSum"
        | RollingMean -> "rollingMean"
        | DenseRank -> "denseRank"
        | CompetitionRank -> "competitionRank"
        // The bucket count rides an additive `"n"` field on the step object, not the tag.
        | NTile _ -> "ntile"
        | CumulMax -> "cumulMax"
        | CumulMin -> "cumulMin"
        | RollingSum -> "rollingSum"

    let private windowOf =
        function
        | "rowNumber" -> Some RowNumber
        | "rank" -> Some Rank
        | "lag" -> Some Lag
        | "lead" -> Some Lead
        | "cumulSum" -> Some CumulSum
        // Legacy alias — the pre-rename wire tag (operator rename 2026-07-19); normalises on re-encode.
        | "cumSum" -> Some CumulSum
        | "rollingMean" -> Some RollingMean
        | "denseRank" -> Some DenseRank
        | "competitionRank" -> Some CompetitionRank
        | "cumulMax" -> Some CumulMax
        | "cumulMin" -> Some CumulMin
        | "rollingSum" -> Some RollingSum
        // "ntile" is NOT here: it carries a bucket count, so only the step decoder (which can see
        // the sibling `"n"` field) can build it.
        | _ -> None

    let private dirTag =
        function
        | Asc -> "asc"
        | Desc -> "desc"

    let private dirOf =
        function
        | "desc" -> Desc
        | _ -> Asc

    let private scalarTag =
        function
        | Abs -> "abs"
        | Round -> "round"
        | Floor -> "floor"
        | Ceil -> "ceil"
        | Length -> "length"
        | Lower -> "lower"
        | Upper -> "upper"
        | Substr -> "substr"
        | DatePart -> "datePart"
        | Concat -> "concat"
        | Trim -> "trim"
        | Replace -> "replace"
        | DateDiffDays -> "dateDiffDays"
        | Sqrt -> "sqrt"
        | Least -> "least"
        | Greatest -> "greatest"
        | IndexOf -> "indexOf"
        | Pow -> "pow"
        | Exp -> "exp"
        | Ln -> "ln"
        | Log10 -> "log10"
        | DateTrunc -> "dateTrunc"

    let private scalarOf =
        function
        | "abs" -> Some Abs
        | "round" -> Some Round
        | "floor" -> Some Floor
        | "ceil" -> Some Ceil
        | "length" -> Some Length
        | "lower" -> Some Lower
        | "upper" -> Some Upper
        | "substr" -> Some Substr
        | "datePart" -> Some DatePart
        | "concat" -> Some Concat
        | "trim" -> Some Trim
        | "replace" -> Some Replace
        | "dateDiffDays" -> Some DateDiffDays
        | "sqrt" -> Some Sqrt
        | "least" -> Some Least
        | "greatest" -> Some Greatest
        | "indexOf" -> Some IndexOf
        | "pow" -> Some Pow
        | "exp" -> Some Exp
        | "ln" -> Some Ln
        | "log10" -> Some Log10
        | "dateTrunc" -> Some DateTrunc
        | _ -> None

    let private binTag =
        function
        | Add -> "add"
        | Sub -> "sub"
        | Mul -> "mul"
        | Div -> "div"
        | Mod -> "mod"
        | Eq -> "eq"
        | Ne -> "ne"
        | Lt -> "lt"
        | Le -> "le"
        | Gt -> "gt"
        | Ge -> "ge"
        | And -> "and"
        | Or -> "or"
        | Contains -> "contains"
        | StartsWith -> "startsWith"
        | EndsWith -> "endsWith"

    let private binOf =
        function
        | "add" -> Some Add
        | "sub" -> Some Sub
        | "mul" -> Some Mul
        | "div" -> Some Div
        | "mod" -> Some Mod
        | "eq" -> Some Eq
        | "ne" -> Some Ne
        | "lt" -> Some Lt
        | "le" -> Some Le
        | "gt" -> Some Gt
        | "ge" -> Some Ge
        | "and" -> Some And
        | "or" -> Some Or
        | "contains" -> Some Contains
        | "startsWith" -> Some StartsWith
        | "endsWith" -> Some EndsWith
        | _ -> None

    // ---- a single literal cell (type-tagged so decode reconstructs the scalar) ----

    let private cellToJson (c: Cell) : JVal =
        match c with
        | Null -> Canonical.typed "Null" []
        | Int i -> Canonical.typed "Int" [ "value", JInt i ]
        | Float f -> Canonical.typed "Float" [ "value", JFloat f ]
        | Bool b -> Canonical.typed "Bool" [ "value", JBool b ]
        | Str s -> Canonical.typed "Str" [ "value", JStr s ]
        | Date s -> Canonical.typed "Date" [ "value", JStr s ]
        | Timestamp s -> Canonical.typed "Timestamp" [ "value", JStr s ]
        // Phase 277: the canonical decimal TEXT, a JSON string, as the column codec carries it
        // (Core `DECISIONS.md` D72 K5) — a number token would have been through a float.
        | Decimal s -> Canonical.typed "Decimal" [ "value", JStr s ]
        // Phase 895: the canonical digits, a JSON string (`Int64Text`; the specification's `Int64`
        // cell) — a number token past 2^53 has already been through a double in a JavaScript reader.
        | Int64 v -> Canonical.typed "Int64" [ "value", JStr(string v) ]

    /// The refusal of a literal whose `value` is not of its `$type`: a `TypeMismatch` naming the
    /// column type the tag denotes (Core `1.0.0` types the expected side), or, for a tag outside
    /// the cell vocabulary, the unknown-tag refusal.
    let private litMismatch (tag: string) : ColumnError =
        let known =
            match tag with
            | "Int" -> Some IntType
            | "Float" -> Some FloatType
            | "Bool" -> Some BoolType
            | "Str" -> Some StringType
            | "Date" -> Some DateType
            | "Timestamp" -> Some(TimestampType TimeUnit.Seconds)
            | "Decimal" -> Some DecimalType
            | "Int64" -> Some Int64Type
            | _ -> None

        match known with
        | Some ty -> TypeMismatch("lit", ty, "value")
        | None ->
            WireRefusal.unknownTag (
                tag,
                [ "Null"
                  "Int"
                  "Float"
                  "Bool"
                  "Str"
                  "Date"
                  "Timestamp"
                  "Decimal"
                  "Int64" ]
            )

    let private cellOfJson (el: JVal) : Result<Cell, ColumnError> =
        match el with
        | JObj fields ->
            let find k =
                fields |> List.tryFind (fun (n, _) -> n = k) |> Option.map snd

            match find "$type" with
            | Some(JStr "Null") -> Ok Null
            | Some(JStr t) ->
                match find "value", t with
                | Some(JInt i), "Int" -> Ok(Int i)
                | Some(JFloat f), "Float" -> Ok(Float f)
                | Some(JInt i), "Float" -> Ok(Float(float i))
                | Some(JBool b), "Bool" -> Ok(Bool b)
                | Some(JStr s), "Str" -> Ok(Str s)
                // Phase 604 (D83): a date or an instant is its ONE canonical text (`TemporalText`), as a
                // column's cells already are; any other text is refused, so one value has one spelling and
                // one pipeline hash.
                | Some(JStr s), "Date" when TemporalText.isCanonicalDate s -> Ok(Date s)
                | Some(JStr s), "Timestamp" when TemporalText.isCanonicalTimestamp s -> Ok(Timestamp s)
                // Decimal text, canonicalised on read; an integer token is exact and read too, and
                // anything else — a fractional number token included — is refused (D72 K5).
                // A text past the digit limit (Phase 827) is named by the limit.
                | Some(JStr s), "Decimal" when DecimalArith.isPastLimit s ->
                    Error(MalformedShape("lit: a decimal holds at most " + string DecimalArith.maxDigits + " digits"))
                | Some(JStr s), "Decimal" ->
                    match DecimalText.tryCanonical s with
                    | Some canonical -> Ok(Decimal canonical)
                    | None -> Error(litMismatch t)
                | Some(JInt i), "Decimal" -> Ok(Decimal(string i))
                // Phase 895: only the canonical text is read, as for a date; a number token, a text
                // in another spelling and a text outside the range are each refused.
                | Some(JStr s), "Int64" ->
                    match Int64Text.tryParse s with
                    | Some v -> Ok(Int64 v)
                    | None -> Error(litMismatch t)
                | _ -> Error(litMismatch t)
            | _ -> Error(MissingField "lit.$type")
        | _ -> Error(MalformedShape "lit: expected object")

    // ---- ColExpr ----

    // ---- scalar slots (`0.23.0`) ----
    // A LITERAL slot encodes exactly as the bare value did before this type existed, so every
    // pre-`0.23.0` pipeline is byte-identical on the wire and every pre-`0.23.0` document still
    // decodes. A param is the one new shape: `{"$param":"<name>"}`, an object where a scalar was,
    // which no literal spelling of an int or a column name can collide with.
    let private slotJson (litJson: 'T -> JVal) (s: Slot<'T>) : JVal =
        match s with
        | Slot.Lit v -> litJson v
        | Slot.Param n -> JObj [ "$param", JStr n ]

    let private slotOf
        (litOf: JVal -> Result<'T, ColumnError>)
        (what: string)
        (el: JVal)
        : Result<Slot<'T>, ColumnError> =
        match el with
        | JObj fields ->
            match fields |> List.tryFind (fun (n, _) -> n = "$param") with
            | Some(_, JStr n) -> Ok(Slot.Param n)
            | Some _ -> Error(MalformedShape("\"$param\" must be a JSON string (" + what + ")"))
            | None -> Error(MalformedShape(what + ": an object here is a parameter slot and must carry \"$param\""))
        | _ -> litOf el |> Result.map Slot.Lit

    let private intOf el =
        match el with
        | JInt i -> Ok i
        | _ -> Error(MalformedShape "expected int")

    // ---- the rounding policy (Phase 277) ----
    // The ONE place a `RoundingMode` is spelled: a total round trip over the seven modes. The scale
    // is an integer slot in the same wire form as `Limit`'s count.

    let private modeTag (m: RoundingMode) : string =
        match m with
        | RoundingMode.HalfEven -> "half-even"
        | RoundingMode.HalfUp -> "half-up"
        | RoundingMode.HalfDown -> "half-down"
        | RoundingMode.Up -> "up"
        | RoundingMode.Down -> "down"
        | RoundingMode.Ceiling -> "ceiling"
        | RoundingMode.Floor -> "floor"

    let private allModes: RoundingMode list =
        [ RoundingMode.HalfEven
          RoundingMode.HalfUp
          RoundingMode.HalfDown
          RoundingMode.Up
          RoundingMode.Down
          RoundingMode.Ceiling
          RoundingMode.Floor ]

    let private modeOf (tag: string) : RoundingMode option =
        allModes |> List.tryFind (fun m -> modeTag m = tag)

    let private roundingJson (r: Rounding) : JVal =
        JObj [ "mode", JStr(modeTag r.Mode); "scale", slotJson JInt r.Scale ]

    // ---- the curve vocabulary (Phase 596) ----
    // The ONE place an `InterpKind` and an `InterpOutside` are spelled, each a total round trip.

    let private interpKinds: (InterpKind * string) list =
        [ InterpKind.Linear, "linear"
          InterpKind.Step, "step"
          InterpKind.MonotoneCubic, "monotoneCubic" ]

    let private interpOutsides: (InterpOutside * string) list =
        [ InterpOutside.Clamp, "clamp"; InterpOutside.Null, "null" ]

    let private tagIn (table: ('a * string) list) (v: 'a) : string =
        table |> List.find (fun (k, _) -> k = v) |> snd

    let private knotsJson (knots: (float * float) list) : JVal =
        JArr(knots |> List.map (fun (x, y) -> JArr [ JFloat x; JFloat y ]))

    let rec encodeExpr (e: ColExpr) : JVal =
        match e with
        | Col name -> Canonical.typed "col" [ "name", JStr name ]
        | Lit c -> Canonical.typed "lit" [ "cell", cellToJson c ]
        | Param name -> Canonical.typed "param" [ "name", JStr name ]
        | Binary(op, a, b) ->
            Canonical.typed "binary" [ "op", JStr(binTag op); "left", encodeExpr a; "right", encodeExpr b ]
        | Not inner -> Canonical.typed "not" [ "expr", encodeExpr inner ]
        | Coalesce exprs -> Canonical.typed "coalesce" [ "exprs", JArr(exprs |> List.map encodeExpr) ]
        | Case(cases, elseExpr) ->
            Canonical.typed
                "case"
                [ "cases",
                  JArr(
                      cases
                      |> List.map (fun (w, t) -> JObj [ "when", encodeExpr w; "then", encodeExpr t ])
                  )
                  "else", encodeExpr elseExpr ]
        | Cast(ty, inner) -> Canonical.typed "cast" [ "type", JStr(ColumnType.tag ty); "expr", encodeExpr inner ]
        | ApplyFn(fn, args) ->
            Canonical.typed "apply" [ "fn", JStr(scalarTag fn); "args", JArr(args |> List.map encodeExpr) ]
        | InList(subject, items) ->
            Canonical.typed "in" [ "expr", encodeExpr subject; "items", JArr(items |> List.map encodeExpr) ]
        | InParam(subject, name) -> Canonical.typed "in" [ "expr", encodeExpr subject; "param", JStr name ]
        | IsNull inner -> Canonical.typed "isNull" [ "expr", encodeExpr inner ]
        | Now grain -> Canonical.typed "now" [ "grain", JStr(NowGrain.tag grain) ]
        | Quotient(a, b, r) ->
            Canonical.typed
                "quotient"
                [ "dividend", encodeExpr a
                  "divisor", encodeExpr b
                  "rounding", roundingJson r ]
        | Rounded(x, r) -> Canonical.typed "rounded" [ "expr", encodeExpr x; "rounding", roundingJson r ]
        | Convert(x, u) -> Canonical.typed "convert" [ "expr", encodeExpr x; "unit", JStr(Unit.render u) ]
        | Arg name -> Canonical.typed "arg" [ "name", JStr name ]
        // `invoke`, not `call`: Phase 93 made `call` a lenient spelling of `apply`.
        | Call(name, args) -> Canonical.typed "invoke" [ "name", JStr name; "args", JArr(args |> List.map encodeExpr) ]
        | Interpolate(x, knots, kind, outside) ->
            Canonical.typed
                "interpolate"
                [ "expr", encodeExpr x
                  "knots", knotsJson knots
                  "kind", JStr(tagIn interpKinds kind)
                  "outside", JStr(tagIn interpOutsides outside) ]
        // Phase 744: the same tag, with `param` in place of `knots`, as `in` carries `param` in place of
        // `items`; the literal form's bytes do not move.
        | InterpolateParam(x, name, kind, outside) ->
            Canonical.typed
                "interpolate"
                [ "expr", encodeExpr x
                  "param", JStr name
                  "kind", JStr(tagIn interpKinds kind)
                  "outside", JStr(tagIn interpOutsides outside) ]
        // Phase 756: the parameter's document with the cells it was bound to, each as a `lit` carries one.
        | InterpolateBound(x, name, value, kind, outside) ->
            Canonical.typed
                "interpolate"
                [ "expr", encodeExpr x
                  "param", JStr name
                  "value", JArr(value |> List.map cellToJson)
                  "kind", JStr(tagIn interpKinds kind)
                  "outside", JStr(tagIn interpOutsides outside) ]

    let private field k el =
        match el with
        | JObj fields ->
            match fields |> List.tryFind (fun (n, _) -> n = k) with
            | Some(_, v) -> Ok v
            | None -> Error(MissingField k)
        | _ -> Error(MalformedShape("expected object for field " + k))

    let private tryField k el =
        match el with
        | JObj fields -> fields |> List.tryFind (fun (n, _) -> n = k) |> Option.map snd
        | _ -> None

    /// Phase 92 (lenient-ingest) — accept exactly one of the canonical field or its observed
    /// alias (the SQL/pandas prior, pilot-4 census); both present is ambiguous (didactic),
    /// neither reports the canonical name.
    let private fieldAliased (canonical: string) (alias: string) el =
        match tryField canonical el, tryField alias el with
        | Some v, None
        | None, Some v -> Ok v
        | Some _, Some _ ->
            Error(MalformedShape("give \"" + canonical + "\" (canonical) or \"" + alias + "\" (alias), not both"))
        | None, None -> Error(MissingField canonical)

    let private strOf el =
        match el with
        | JStr s -> Ok s
        | _ -> Error(MalformedShape "expected string")

    let private arrOf el =
        match el with
        | JArr xs -> Ok xs
        | _ -> Error(MalformedShape "expected array")

    let private kindOf el = field "$type" el |> Result.bind strOf

    let private mapM (f: 'a -> Result<'b, ColumnError>) (xs: 'a list) : Result<'b list, ColumnError> =
        let rec go acc =
            function
            | [] -> Ok(List.rev acc)
            | x :: rest -> f x |> Result.bind (fun v -> go (v :: acc) rest)

        go [] xs

    /// A rounding policy: `mode` one of the seven spellings (anything else is `UnknownType` naming
    /// them), `scale` an integer slot.
    let private roundingOf (el: JVal) : Result<Rounding, ColumnError> =
        field "mode" el
        |> Result.bind strOf
        |> Result.bind (fun ms ->
            match modeOf ms with
            | None -> Error(WireRefusal.unknownTag (ms, allModes |> List.map modeTag))
            | Some mode ->
                field "scale" el
                |> Result.bind (slotOf intOf "rounding scale")
                |> Result.map (fun scale -> { Scale = scale; Mode = mode }))

    /// A knot coordinate: a float token, or an integer token read as its float.
    let private knotNum (el: JVal) : Result<float, ColumnError> =
        match el with
        | JFloat f -> Ok f
        | JInt i -> Ok(float i)
        | _ -> Error(MalformedShape "interpolate: a knot is a two-number array [x, y]")

    let private knotsOf (el: JVal) : Result<(float * float) list, ColumnError> =
        arrOf el
        |> Result.bind (
            mapM (fun k ->
                match k with
                | JArr [ x; y ] -> knotNum x |> Result.bind (fun x -> knotNum y |> Result.map (fun y -> x, y))
                | _ -> Error(MalformedShape "interpolate: a knot is a two-number array [x, y]"))
        )

    let private tagOf (table: ('a * string) list) (el: JVal) : Result<'a, ColumnError> =
        strOf el
        |> Result.bind (fun t ->
            match table |> List.tryFind (fun (_, tag) -> tag = t) with
            | Some(v, _) -> Ok v
            | None -> Error(WireRefusal.unknownTag (t, table |> List.map snd)))

    let rec decodeExpr (el: JVal) : Result<ColExpr, ColumnError> =
        kindOf el
        |> Result.bind (fun k ->
            match k with
            | "col" -> field "name" el |> Result.bind strOf |> Result.map Col
            | "lit" -> field "cell" el |> Result.bind cellOfJson |> Result.map Lit
            | "param" -> field "name" el |> Result.bind strOf |> Result.map Param
            | "binary" ->
                field "op" el
                |> Result.bind strOf
                |> Result.bind (fun ops ->
                    match binOf ops with
                    | None ->
                        Error(
                            WireRefusal.unknownTag (
                                ops,
                                [ "add"
                                  "sub"
                                  "mul"
                                  "div"
                                  "mod"
                                  "eq"
                                  "ne"
                                  "lt"
                                  "le"
                                  "gt"
                                  "ge"
                                  "and"
                                  "or"
                                  "contains"
                                  "startsWith"
                                  "endsWith" ]
                            )
                        )
                    | Some op ->
                        field "left" el
                        |> Result.bind decodeExpr
                        |> Result.bind (fun a ->
                            field "right" el
                            |> Result.bind decodeExpr
                            |> Result.map (fun b -> Binary(op, a, b))))
            | "not" -> field "expr" el |> Result.bind decodeExpr |> Result.map Not
            | "coalesce" ->
                field "exprs" el
                |> Result.bind arrOf
                |> Result.bind (mapM decodeExpr)
                |> Result.map Coalesce
            | "case" ->
                field "cases" el
                |> Result.bind arrOf
                |> Result.bind (
                    mapM (fun c ->
                        field "when" c
                        |> Result.bind decodeExpr
                        |> Result.bind (fun w ->
                            field "then" c |> Result.bind decodeExpr |> Result.map (fun t -> w, t)))
                )
                |> Result.bind (fun cases ->
                    field "else" el
                    |> Result.bind decodeExpr
                    |> Result.map (fun e -> Case(cases, e)))
            | "cast" ->
                field "type" el
                |> Result.bind strOf
                |> Result.bind (fun ts ->
                    match ColumnType.ofTag ts with
                    | None -> Error(UnknownType(ts, ColumnType.all))
                    | Some ty ->
                        field "expr" el
                        |> Result.bind decodeExpr
                        |> Result.map (fun inner -> Cast(ty, inner)))
            // Phase 93 — `call` aliases `apply` (same fn/args fields); Phase 94 adds the
            // third observed spelling `fn` ({"$type":"fn","fn":"lower","args":[…]}).
            | "apply"
            | "call"
            | "fn" ->
                field "fn" el
                |> Result.bind strOf
                |> Result.bind (fun fns ->
                    match scalarOf fns with
                    | None ->
                        Error(
                            WireRefusal.unknownTag (
                                fns,
                                [ "abs"
                                  "round"
                                  "floor"
                                  "ceil"
                                  "length"
                                  "lower"
                                  "upper"
                                  "substr"
                                  "datePart"
                                  "concat"
                                  "trim"
                                  "replace"
                                  "dateDiffDays"
                                  "sqrt"
                                  "least"
                                  "greatest"
                                  "indexOf"
                                  "pow"
                                  "exp"
                                  "ln"
                                  "log10"
                                  "dateTrunc" ]
                            )
                        )
                    | Some fn ->
                        field "args" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM decodeExpr)
                        |> Result.map (fun args -> ApplyFn(fn, args)))
            | "in" ->
                field "expr" el
                |> Result.bind decodeExpr
                |> Result.bind (fun subject ->
                    // Phase 91 — exactly one of `items` (literal list) / `param` (a bound
                    // multi-select list param).
                    match tryField "items" el, tryField "param" el with
                    | Some ij, None ->
                        arrOf ij
                        |> Result.bind (mapM decodeExpr)
                        |> Result.map (fun items -> InList(subject, items))
                    | None, Some pj -> strOf pj |> Result.map (fun p -> InParam(subject, p))
                    | Some _, Some _ ->
                        Error(
                            MalformedShape(
                                "in: give exactly ONE of \"items\" (a literal list) or \"param\" (a multi-select list param), not both"
                            )
                        )
                    | None, None -> Error(MissingField "items"))
            | "isNull" -> field "expr" el |> Result.bind decodeExpr |> Result.map IsNull
            | "arg" -> field "name" el |> Result.bind strOf |> Result.map Arg
            | "invoke" ->
                field "name" el
                |> Result.bind strOf
                |> Result.bind (fun name ->
                    field "args" el
                    |> Result.bind arrOf
                    |> Result.bind (mapM decodeExpr)
                    |> Result.map (fun args -> Call(name, args)))
            | "interpolate" ->
                field "expr" el
                |> Result.bind decodeExpr
                |> Result.bind (fun x ->
                    // Phase 744 — exactly one of `knots` (the literal curve) / `param` (a knot parameter),
                    // as `in` takes exactly one of `items` / `param`.
                    // Phase 756 — `value` (the cells a knot parameter is bound to) only beside `param`.
                    let knots =
                        match tryField "knots" el, tryField "param" el, tryField "value" el with
                        | Some kj, None, None -> knotsOf kj |> Result.map Choice1Of3
                        | None, Some pj, None -> strOf pj |> Result.map Choice2Of3
                        | None, Some pj, Some vj ->
                            strOf pj
                            |> Result.bind (fun name ->
                                arrOf vj
                                |> Result.bind (mapM cellOfJson)
                                |> Result.map (fun value -> Choice3Of3(name, value)))
                        | _, None, Some _ ->
                            Error(
                                MalformedShape(
                                    "interpolate: \"value\" is the value a knot parameter is bound to, so it goes with \"param\""
                                )
                            )
                        | Some _, Some _, _ ->
                            Error(
                                MalformedShape(
                                    "interpolate: give exactly ONE of \"knots\" (the curve's [x, y] pairs) or \"param\" (a knot parameter), not both"
                                )
                            )
                        | None, None, None -> Error(MissingField "knots")

                    knots
                    |> Result.bind (fun knots ->
                        field "kind" el
                        |> Result.bind (tagOf interpKinds)
                        |> Result.bind (fun kind ->
                            field "outside" el
                            |> Result.bind (tagOf interpOutsides)
                            |> Result.map (fun outside ->
                                match knots with
                                | Choice1Of3 knots -> Interpolate(x, knots, kind, outside)
                                | Choice2Of3 name -> InterpolateParam(x, name, kind, outside)
                                | Choice3Of3(name, value) -> InterpolateBound(x, name, value, kind, outside)))))
            | "convert" ->
                field "unit" el
                |> Result.bind strOf
                |> Result.bind (fun text ->
                    match Unit.parse text with
                    | Error _ -> Error(MalformedShape("convert: '" + text + "' is not a unit"))
                    | Ok u -> field "expr" el |> Result.bind decodeExpr |> Result.map (fun x -> Convert(x, u)))
            | "quotient" ->
                field "dividend" el
                |> Result.bind decodeExpr
                |> Result.bind (fun a ->
                    field "divisor" el
                    |> Result.bind decodeExpr
                    |> Result.bind (fun b ->
                        field "rounding" el
                        |> Result.bind roundingOf
                        |> Result.map (fun r -> Quotient(a, b, r))))
            | "rounded" ->
                field "expr" el
                |> Result.bind decodeExpr
                |> Result.bind (fun x ->
                    field "rounding" el
                    |> Result.bind roundingOf
                    |> Result.map (fun r -> Rounded(x, r)))
            | "now" ->
                field "grain" el
                |> Result.bind strOf
                |> Result.bind (fun gs ->
                    match NowGrain.ofTag gs with
                    | Some g -> Ok(Now g)
                    | None -> Error(WireRefusal.unknownTag (gs, NowGrain.allTags)))
            // Phase 93 — expression-level string-predicate spellings (stretch-wave-2 census):
            // {"$type":"contains","expr":X,"other":Y} (also left/right) denotes exactly
            // Binary(Contains, X, Y); same for startsWith/endsWith. Canonical stays the
            // "binary" form — these normalise on re-encode.
            | "contains"
            | "startsWith"
            | "endsWith" ->
                let op =
                    match k with
                    | "contains" -> Contains
                    | "startsWith" -> StartsWith
                    | _ -> EndsWith

                fieldAliased "left" "expr" el
                |> Result.bind decodeExpr
                |> Result.bind (fun subject ->
                    fieldAliased "right" "other" el
                    |> Result.bind decodeExpr
                    |> Result.map (fun rhs -> Binary(op, subject, rhs)))
            // Phase 94 — flat logical spellings (pilot-5 census): SQL-prior models emit
            // {"$type":"or","exprs":[e1,e2,…]} (variadic) or {"$type":"and","left":X,"right":Y}
            // instead of the canonical nested "binary". A variadic list left-folds into the
            // nested form (and/or are associative); canonical stays "binary" — these
            // normalise on re-encode.
            | "and"
            | "or" ->
                let op = if k = "and" then And else Or

                match tryField "exprs" el with
                | Some exprsEl ->
                    arrOf exprsEl
                    |> Result.bind (mapM decodeExpr)
                    |> Result.bind (function
                        | [] -> Error(MalformedShape(k + ".exprs: expected a non-empty array"))
                        | [ single ] -> Ok single
                        | first :: rest -> Ok(rest |> List.fold (fun acc e -> Binary(op, acc, e)) first))
                | None ->
                    fieldAliased "left" "expr" el
                    |> Result.bind decodeExpr
                    |> Result.bind (fun a ->
                        fieldAliased "right" "other" el
                        |> Result.bind decodeExpr
                        |> Result.map (fun b -> Binary(op, a, b)))
            // Phase 94 — flat comparison spellings, the same class ("eq" sighted in the
            // pilot-5 window): {"$type":"eq","left":X,"right":Y} denotes exactly
            // Binary(Eq, X, Y); same for ne/lt/le/gt/ge.
            | "eq"
            | "ne"
            | "lt"
            | "le"
            | "gt"
            | "ge" ->
                let op =
                    match k with
                    | "eq" -> Eq
                    | "ne" -> Ne
                    | "lt" -> Lt
                    | "le" -> Le
                    | "gt" -> Gt
                    | _ -> Ge

                fieldAliased "left" "expr" el
                |> Result.bind decodeExpr
                |> Result.bind (fun a ->
                    fieldAliased "right" "other" el
                    |> Result.bind decodeExpr
                    |> Result.map (fun b -> Binary(op, a, b)))
            // Phase 94 — flat scalar-fn spellings: {"$type":"lower","expr":X} /
            // {"$type":"concat","args":[…]} denote ApplyFn(fn, args). The scalar-fn
            // name vocabulary is disjoint from the node-kind vocabulary, so the
            // mapping is one-to-one; canonical stays "apply".
            | other when (scalarOf other).IsSome ->
                let fn = (scalarOf other).Value

                (match tryField "args" el with
                 | Some argsEl -> arrOf argsEl |> Result.bind (mapM decodeExpr)
                 | None -> field "expr" el |> Result.bind decodeExpr |> Result.map List.singleton)
                |> Result.map (fun args -> ApplyFn(fn, args))
            | other ->
                Error(
                    WireRefusal.unknownTag (
                        other,
                        [ "col"
                          "lit"
                          "param"
                          "binary"
                          "not"
                          "coalesce"
                          "case"
                          "cast"
                          "apply"
                          "in"
                          "isNull"
                          "now"
                          "quotient"
                          "rounded"
                          "convert"
                          "arg"
                          "invoke"
                          "interpolate" ]
                    )
                ))

    // ---- shared small encoders ----

    let private pairJson (a, b) = JObj [ "a", JStr a; "b", JStr b ]

    let private pairOf el =
        field "a" el
        |> Result.bind strOf
        |> Result.bind (fun a -> field "b" el |> Result.bind strOf |> Result.map (fun b -> a, b))

    let private strList (xs: string list) = JArr(xs |> List.map JStr)

    let private strListOf el = arrOf el |> Result.bind (mapM strOf)

    /// A plain `(column, direction)` key — a `WindowSpec.OrderBy` entry. NOT a `Sort` key: a
    /// window's frame ordering was not asked for as a slot, and widening it too would be a breaking
    /// change taken on a symmetry argument rather than on a demand.
    ///
    /// `0.28.0` — the member is `column`, not `col`: a member whose only honest name is "the
    /// column" is spelled out (DECISIONS D48). `col` remains a decode alias and is never emitted.
    let private orderJson (col: string, dir) =
        JObj [ "column", JStr col; "dir", JStr(dirTag dir) ]

    /// A `Sort` key, whose COLUMN is a slot (`0.23.0`). A literal encodes as the bare string it
    /// always did, so the slot widening cost a pre-`0.23.0` sort nothing on the wire; the MEMBER's
    /// spelling then moved in `0.28.0` (`col` → `column`, D48), which is what does change its bytes.
    let private sortKeyJson (col: Slot<string>, dir) =
        JObj [ "column", slotJson JStr col; "dir", JStr(dirTag dir) ]

    /// The shared key decoder, parameterised over how the COLUMN half reads — so the alias set
    /// (`col`, `descending`, `direction`) has one definition across a `Sort` key and a window's
    /// frame ordering rather than two that can drift.
    let private keyOfWith (colOf: JVal -> Result<'C, ColumnError>) el =
        // Phase 92 admitted `column` as an alias of `col`; `0.28.0` (D48) swapped which of the two
        // is canonical, so both spellings still decode and `column` is what re-encodes. Boolean
        // `descending` remains an alias for `dir`.
        fieldAliased "column" "col" el
        |> Result.bind colOf
        |> Result.bind (fun n ->
            // Phase 93 — `direction` is a third observed spelling; a directionless entry is
            // the SQL default (asc) — both unambiguous.
            match tryField "dir" el, tryField "descending" el, tryField "direction" el with
            | Some d, None, None
            | None, None, Some d -> strOf d |> Result.map (fun ds -> n, dirOf ds)
            | None, Some(JBool b), None -> Ok(n, (if b then Desc else Asc))
            | None, Some _, None -> Error(MalformedShape "\"descending\" must be a JSON boolean")
            | None, None, None -> Ok(n, Asc)
            | _ ->
                Error(
                    MalformedShape
                        "give ONE of \"dir\" (canonical: asc|desc), \"descending\" (alias boolean), or \"direction\" (alias: asc|desc)"
                ))

    /// A plain key — a window's frame ordering.
    let private orderOf el : Result<string * SortDir, ColumnError> = keyOfWith strOf el

    /// A `Sort` key, whose column may be a slot (`0.23.0`).
    let private sortKeyOf el : Result<Slot<string> * SortDir, ColumnError> =
        keyOfWith (slotOf strOf "sort key column") el

    /// Phase 617 — `weight` is written only where an aggregate has one, so every pipeline written
    /// before it encodes to the same bytes (D57).
    let private aggJson (a: Agg) =
        JObj(
            [ "name", JStr a.Name; "fn", JStr(aggFnTag a.Fn); "of", JStr a.Of ]
            @ (a.Weight |> Option.map (fun w -> "weight", JStr w) |> Option.toList)
        )

    let private aggOf el =
        // Phase 92 — the aggregate-entry aliases: `as` for `name`, `op` for `fn`, `column` for `of`.
        fieldAliased "name" "as" el
        |> Result.bind strOf
        |> Result.bind (fun name ->
            fieldAliased "fn" "op" el
            |> Result.bind strOf
            |> Result.bind (fun fns ->
                match aggFnOf fns with
                | None ->
                    Error(
                        WireRefusal.unknownTag (
                            fns,
                            [ "sum"
                              "mean"
                              "min"
                              "max"
                              "count"
                              "median"
                              "stddev"
                              "first"
                              "last"
                              "countDistinct"
                              "weightedSum"
                              "weightedMean"
                              "weightedVariance"
                              "effectiveN" ]
                        )
                    )
                | Some fn ->
                    fieldAliased "of" "column" el
                    |> Result.bind strOf
                    |> Result.bind (fun ofc ->
                        // Phase 617 — the weight column, where the entry names one; whether `fn`
                        // reads one is the step's check, so a decoded entry re-encodes as written.
                        match tryField "weight" el with
                        | None -> Ok None
                        | Some w -> strOf w |> Result.map Some
                        |> Result.map (fun weight ->
                            { Name = name
                              Fn = fn
                              Of = ofc
                              Weight = weight }))))

    // ---- Transform ----


    /// A fit spec's members, as the fit step writes them and a predict step's `fit` nests them (Phase
    /// 592, D53; Phase 597).
    let private fitFields (spec: FitSpec) : (string * JVal) list =
        ([ "response", JStr spec.Response
           "predictors",
           JArr(
               spec.Predictors
               |> List.map (fun (name, e) -> JObj [ "name", JStr name; "expr", encodeExpr e ])
           )
           "intercept", JBool spec.Intercept
           "groupBy", strList spec.GroupBy
           "family", JStr(DataFrame.fitFamilyTag spec.Family)
           "link", JStr(DataFrame.fitLinkTag spec.Link)
           "control",
           JObj
               [ "maxIter", slotJson JInt spec.Control.MaxIter
                 "tol", slotJson JFloat spec.Control.Tol ]
           "output", JStr(DataFrame.fitOutputTag spec.Output) ]
         @ (match spec.Family with
            | FitFamily.Tweedie power -> [ "power", JFloat power ]
            // Phase 600 (D58 item 10): a fixed θ; an estimated one carries no member.
            | FitFamily.NegativeBinomial(Some theta) -> [ "theta", JFloat theta ]
            | _ -> [])
         @ (spec.Weights |> Option.map (fun w -> "weights", JStr w) |> Option.toList)
         @ (spec.Offset |> Option.map (fun e -> "offset", encodeExpr e) |> Option.toList)
         @ (spec.Ridge |> Option.map (fun r -> "ridge", slotJson JFloat r) |> Option.toList)
         // Phase 598 (D57): `stdErrors` only where the spec names a sandwich variant.
         @ (match spec.StdErrors with
            | FitStdErrors.Classical -> []
            | FitStdErrors.HC0 -> [ "stdErrors", JStr "hc0" ]
            | FitStdErrors.HC1 -> [ "stdErrors", JStr "hc1" ]
            | FitStdErrors.HC2 -> [ "stdErrors", JStr "hc2" ]
            | FitStdErrors.HC3 -> [ "stdErrors", JStr "hc3" ]))

    // ---- Phase 621 (D76): the seeded steps ----

    /// A literal seed: its decimal digits in a JSON string, so a seed past `2⁵³` is the same integer
    /// on a host whose JSON numbers are doubles.
    let private seedJson (seed: int64) : JVal = JStr(string seed)

    let private seedRefusal =
        MalformedShape "a seed is a signed 64-bit integer written as its decimal digits in a JSON string"

    /// The seed a string of canonical decimal digits names: an optional `-`, no leading zero, no
    /// `-0`, inside the signed 64-bit range. Read digit by digit, so no host's number parser or
    /// culture is consulted.
    let private seedOf (el: JVal) : Result<int64, ColumnError> =
        match el with
        | JStr s ->
            let negative = s.StartsWith "-"
            let digits = if negative then s.Substring 1 else s

            let limit =
                if negative then
                    "9223372036854775808"
                else
                    "9223372036854775807"

            let canonical =
                digits.Length >= 1
                && digits.Length <= 19
                && digits |> Seq.forall (fun ch -> ch >= '0' && ch <= '9')
                && (digits = "0" && not negative || digits[0] <> '0')
                && (digits.Length < 19 || digits <= limit)

            if canonical then
                // Accumulated on the seed's own side of zero, so the most negative value is reached
                // without passing through a magnitude the type cannot hold.
                digits
                |> Seq.fold
                    (fun acc ch ->
                        let d = int64 (int ch - int '0')
                        if negative then acc * 10L - d else acc * 10L + d)
                    0L
                |> Ok
            else
                Error seedRefusal
        | _ -> Error seedRefusal

    let private namedExprJson (name: string, e: ColExpr) : JVal =
        JObj [ "name", JStr name; "expr", encodeExpr e ]

    let private kmeansFields (spec: KMeansSpec) : (string * JVal) list =
        [ "groupBy", strList spec.GroupBy
          "features", JArr(spec.Features |> List.map namedExprJson)
          "standardise", JBool spec.Standardise
          "k", slotJson JInt spec.K
          "restarts", JInt spec.Restarts
          "maxIterations", JInt spec.MaxIterations
          "seed", slotJson seedJson spec.Seed
          "silhouette", JBool spec.Silhouette
          "output", JStr(DataFrame.kmeansOutputTag spec.Output) ]

    let private bootstrapFields (spec: BootstrapSpec) : (string * JVal) list =
        [ "groupBy", strList spec.GroupBy ]
        @ (spec.Cluster |> Option.map (fun c -> "cluster", JStr c) |> Option.toList)
        @ [ "replicates", slotJson JInt spec.Replicates
            "seed", slotJson seedJson spec.Seed
            "aggregates", JArr(spec.Aggregates |> List.map aggJson) ]
        @ (spec.Level |> Option.map (fun l -> "level", JFloat l) |> Option.toList)
        @ [ "output", JStr(DataFrame.bootstrapOutputTag spec.Output) ]

    /// Phase 852 (`D852.1`): a downsampling's members, `withheld` only where the spec names a column.
    let private downsampleFields
        (x: string)
        (y: string)
        (count: string * JVal)
        (withheld: string option)
        : (string * JVal) list =
        [ "x", JStr x; "y", JStr y; count ]
        @ (withheld |> Option.map (fun w -> "withheld", JStr w) |> Option.toList)

    let encodeTransform (t: Transform) : JVal =
        match t with
        | Filter pred -> Canonical.typed "filter" [ "pred", encodeExpr pred ]
        // `0.28.0` (D48) — the member is `columns`, not `cols`: it holds the LIST of column renames,
        // and `cols` is the wire format's name for an integer column COUNT. `cols` remains a decode alias
        // and is never emitted.
        | Project pairs -> Canonical.typed "project" [ "columns", JArr(pairs |> List.map pairJson) ]
        | Derive(name, expr) -> Canonical.typed "derive" [ "name", JStr name; "expr", encodeExpr expr ]
        | GroupBy(keys, aggs) ->
            Canonical.typed "groupBy" [ "keys", strList keys; "aggs", JArr(aggs |> List.map aggJson) ]
        | Join(src, on, how) ->
            Canonical.typed
                "join"
                [ "source", ColumnCodec.encodeJson src
                  "on", JArr(on |> List.map pairJson)
                  "how", JStr(joinTag how) ]
        | Window spec ->
            let fields =
                [ "partitionBy", strList spec.PartitionBy
                  "orderBy", JArr(spec.OrderBy |> List.map orderJson)
                  "fn", JStr(windowTag spec.Fn)
                  "of", JStr spec.Of
                  "as", JStr spec.As ]

            Canonical.typed
                "window"
                // Phase 101 — the bucket count is emitted ONLY for `ntile`, so every pre-existing
                // window step's wire is byte-unchanged. `Canonical.write Rendering.CrossHost` sorts keys, so position
                // does not matter.
                (match spec.Fn with
                 | NTile buckets -> fields @ [ "n", JInt buckets ]
                 | _ -> fields)
        | Pivot spec ->
            Canonical.typed
                "pivot"
                [ "index", strList spec.Index
                  "on", JStr spec.On
                  "values", JStr spec.Values
                  "agg", JStr(aggFnTag spec.Agg) ]
        | Unpivot(idVars, valueVars) ->
            Canonical.typed "unpivot" [ "idVars", strList idVars; "valueVars", strList valueVars ]
        | Sort by -> Canonical.typed "sort" [ "by", JArr(by |> List.map sortKeyJson) ]
        | Distinct -> Canonical.typed "distinct" []
        | Limit(n, offset) -> Canonical.typed "limit" [ "n", slotJson JInt n; "offset", slotJson JInt offset ]
        | Union src -> Canonical.typed "union" [ "source", ColumnCodec.encodeJson src ]
        | Intersect src -> Canonical.typed "intersect" [ "source", ColumnCodec.encodeJson src ]
        | Except src -> Canonical.typed "except" [ "source", ColumnCodec.encodeJson src ]
        | Define fd ->
            let paramJson (p: FnParam) =
                JObj(
                    [ "name", JStr p.Name ]
                    @ (match p.Default with
                       | None -> []
                       | Some(Slot.Lit c) -> [ "default", cellToJson c ]
                       | Some(Slot.Param n) -> [ "default", JObj [ "$param", JStr n ] ])
                )

            Canonical.typed
                "define"
                [ "name", JStr fd.Name
                  "params", JArr(fd.Params |> List.map paramJson)
                  "body", encodeExpr fd.Body ]
        // Phase 592 (D53): every member is emitted; `power` only for a Tweedie family, and `weights`,
        // `offset` and `ridge` only where the spec carries them; `stdErrors` (Phase 598) only where it
        // is not classical.
        | Fit spec -> Canonical.typed "fit" (fitFields spec)
        | KMeans spec -> Canonical.typed "kmeans" (kmeansFields spec)
        | Bootstrap spec -> Canonical.typed "bootstrap" (bootstrapFields spec)
        | Lttb spec ->
            Canonical.typed
                "lttb"
                (downsampleFields spec.X spec.Y ("threshold", slotJson JInt spec.Threshold) spec.Withheld)
        | EnvelopeBin spec ->
            Canonical.typed
                "envelopeBin"
                (downsampleFields spec.X spec.Y ("buckets", slotJson JInt spec.Buckets) spec.Withheld)
        // Phase 597 (D56): the model's spec as the fit step's members, the model's source, the scale,
        // and `interval` only where the spec carries one.
        | Predict spec ->
            let model =
                match spec.Model with
                | PredictModel.Training src -> JObj [ "from", JStr "training"; "source", ColumnCodec.encodeJson src ]
                | PredictModel.Coefficients src ->
                    JObj [ "from", JStr "coefficients"; "source", ColumnCodec.encodeJson src ]

            Canonical.typed
                "predict"
                ([ "fit", JObj(fitFields spec.Fit)
                   "model", model
                   "scale",
                   JStr(
                       match spec.Scale with
                       | PredictScale.Link -> "link"
                       | PredictScale.Response -> "response"
                   ) ]
                 @ (spec.Interval
                    |> Option.map (fun i ->
                        "interval",
                        JObj
                            [ "kind",
                              JStr(
                                  match i.Kind with
                                  | IntervalKind.Confidence -> "confidence"
                                  | IntervalKind.Prediction -> "prediction"
                              )
                              "level", slotJson JFloat i.Level ])
                    |> Option.toList))

    /// A function parameter (Phase 596): its `name`, and an optional `default` — a literal cell, or
    /// `{"$param": <name>}`, the slot form every other slot on the wire takes.
    let private fnParamOf (el: JVal) : Result<FnParam, ColumnError> =
        field "name" el
        |> Result.bind strOf
        |> Result.bind (fun name ->
            match tryField "default" el with
            | None -> Ok { Name = name; Default = None }
            | Some d ->
                match tryField "$param" d with
                | Some(JStr n) ->
                    Ok
                        { Name = name
                          Default = Some(Slot.Param n) }
                | Some _ -> Error(MalformedShape "\"$param\" must be a JSON string (function parameter default)")
                | None ->
                    cellOfJson d
                    |> Result.map (fun c ->
                        { Name = name
                          Default = Some(Slot.Lit c) }))

    /// A float literal of a slot: a float token, or an integer token read as its float.
    let private floatOf (el: JVal) : Result<float, ColumnError> =
        match el with
        | JFloat f -> Ok f
        | JInt i -> Ok(float i)
        | _ -> Error(MalformedShape "expected number")

    let private boolOf (el: JVal) : Result<bool, ColumnError> =
        match el with
        | JBool b -> Ok b
        | _ -> Error(MalformedShape "expected boolean")

    /// A member that may be absent.
    let private optionalField (name: string) (f: JVal -> Result<'a, ColumnError>) (el: JVal) =
        match tryField name el with
        | Some v -> f v |> Result.map Some
        | None -> Ok None

    /// A fit step's spec (Phase 592, D53). Every member but `weights`, `offset`, `ridge`, `power`, `theta`
    /// and `stdErrors` is required; `power` is required for, and only read with, a Tweedie family;
    /// `theta` is read only with a negative binomial family, which estimates θ without it (Phase 600). A
    /// family and link the estimator does not fit (`Glm.admitted`) is refused by name.
    /// `stdErrors` (Phase 598, D57) is `classical`, `hc0` to `hc3`, or `robust` — the default variant,
    /// `hc3` — and classical where absent.
    let private fitSpecOf (el: JVal) : Result<FitSpec, ColumnError> =
        let tag (table: (string * 'a) list) (s: string) : Result<'a, ColumnError> =
            match table |> List.tryFind (fun (t, _) -> t = s) with
            | Some(_, v) -> Ok v
            | None -> Error(WireRefusal.unknownTag (s, table |> List.map fst))

        let predictorOf (p: JVal) =
            field "name" p
            |> Result.bind strOf
            |> Result.bind (fun name -> field "expr" p |> Result.bind decodeExpr |> Result.map (fun e -> name, e))

        field "response" el
        |> Result.bind strOf
        |> Result.bind (fun response ->
            field "predictors" el
            |> Result.bind arrOf
            |> Result.bind (mapM predictorOf)
            |> Result.bind (fun predictors ->
                field "intercept" el
                |> Result.bind boolOf
                |> Result.bind (fun intercept ->
                    field "groupBy" el
                    |> Result.bind strListOf
                    |> Result.bind (fun groupBy ->
                        field "family" el
                        |> Result.bind strOf
                        |> Result.bind (fun familyTag ->
                            match familyTag with
                            | "tweedie" -> field "power" el |> Result.bind floatOf |> Result.map FitFamily.Tweedie
                            | "negativeBinomial" ->
                                optionalField "theta" floatOf el |> Result.map FitFamily.NegativeBinomial
                            | other ->
                                tag
                                    [ "gaussian", FitFamily.Gaussian
                                      "poisson", FitFamily.Poisson
                                      "gamma", FitFamily.Gamma
                                      "quasiPoisson", FitFamily.QuasiPoisson
                                      "binomial", FitFamily.Binomial
                                      "quasiBinomial", FitFamily.QuasiBinomial
                                      "inverseGaussian", FitFamily.InverseGaussian ]
                                    other
                                |> Result.mapError (fun _ ->
                                    WireRefusal.unknownTag (
                                        other,
                                        [ "gaussian"
                                          "poisson"
                                          "gamma"
                                          "tweedie"
                                          "quasiPoisson"
                                          "binomial"
                                          "quasiBinomial"
                                          "inverseGaussian"
                                          "negativeBinomial" ]
                                    )))
                        |> Result.bind (fun family ->
                            field "link" el
                            |> Result.bind strOf
                            |> Result.bind (
                                tag
                                    [ "identity", FitLink.Identity
                                      "log", FitLink.Log
                                      "logit", FitLink.Logit
                                      "probit", FitLink.Probit
                                      "cloglog", FitLink.Cloglog
                                      "inverse", FitLink.Inverse
                                      "inverseSquare", FitLink.InverseSquare
                                      "sqrt", FitLink.Sqrt ]
                            )
                            // Phase 600 (D58 item 10): a pair the estimator does not fit is refused
                            // here, by name, never carried to the step.
                            |> Result.bind (fun link ->
                                if DataFrame.fitAdmitted family link then
                                    Ok link
                                else
                                    Error(
                                        MalformedShape(
                                            "fit: the "
                                            + DataFrame.fitFamilyTag family
                                            + " family is not fitted under the "
                                            + DataFrame.fitLinkTag link
                                            + " link"
                                        )
                                    ))
                            |> Result.bind (fun link ->
                                field "control" el
                                |> Result.bind (fun c ->
                                    field "maxIter" c
                                    |> Result.bind (slotOf intOf "fit maxIter")
                                    |> Result.bind (fun maxIter ->
                                        field "tol" c
                                        |> Result.bind (slotOf floatOf "fit tol")
                                        |> Result.map (fun tol -> { MaxIter = maxIter; Tol = tol })))
                                |> Result.bind (fun control ->
                                    field "output" el
                                    |> Result.bind strOf
                                    |> Result.bind (
                                        tag
                                            [ "coefficients", FitOutput.Coefficients
                                              "summary", FitOutput.Summary
                                              "fitted", FitOutput.Fitted
                                              "residuals", FitOutput.Residuals ]
                                    )
                                    |> Result.bind (fun output ->
                                        optionalField "weights" strOf el
                                        |> Result.bind (fun weights ->
                                            optionalField "offset" decodeExpr el
                                            |> Result.bind (fun offset ->
                                                optionalField "ridge" (slotOf floatOf "fit ridge") el
                                                |> Result.bind (fun ridge ->
                                                    optionalField
                                                        "stdErrors"
                                                        (strOf
                                                         >> Result.bind (
                                                             tag
                                                                 [ "classical", FitStdErrors.Classical
                                                                   "hc0", FitStdErrors.HC0
                                                                   "hc1", FitStdErrors.HC1
                                                                   "hc2", FitStdErrors.HC2
                                                                   "hc3", FitStdErrors.HC3
                                                                   "robust", FitStdErrors.Robust ]
                                                         ))
                                                        el
                                                    |> Result.map (fun stdErrors ->
                                                        { Response = response
                                                          Predictors = predictors
                                                          Intercept = intercept
                                                          GroupBy = groupBy
                                                          Weights = weights
                                                          Offset = offset
                                                          Ridge = ridge
                                                          Family = family
                                                          Link = link
                                                          Control = control
                                                          Output = output
                                                          StdErrors =
                                                            stdErrors
                                                            |> Option.defaultValue FitStdErrors.Classical }))))))))))))

    /// Phase 621 (D76): a `kmeans` step's members. Every one is required: the wire carries no default.
    let private kmeansSpecOf (el: JVal) : Result<KMeansSpec, ColumnError> =
        let featureOf (p: JVal) =
            field "name" p
            |> Result.bind strOf
            |> Result.bind (fun name -> field "expr" p |> Result.bind decodeExpr |> Result.map (fun e -> name, e))

        field "groupBy" el
        |> Result.bind strListOf
        |> Result.bind (fun groupBy ->
            field "features" el
            |> Result.bind arrOf
            |> Result.bind (mapM featureOf)
            |> Result.bind (fun features ->
                field "standardise" el
                |> Result.bind boolOf
                |> Result.bind (fun standardise ->
                    field "k" el
                    |> Result.bind (slotOf intOf "kmeans k")
                    |> Result.bind (fun k ->
                        field "restarts" el
                        |> Result.bind intOf
                        |> Result.bind (fun restarts ->
                            field "maxIterations" el
                            |> Result.bind intOf
                            |> Result.bind (fun maxIterations ->
                                field "seed" el
                                |> Result.bind (slotOf seedOf "kmeans seed")
                                |> Result.bind (fun seed ->
                                    field "silhouette" el
                                    |> Result.bind boolOf
                                    |> Result.bind (fun silhouette ->
                                        field "output" el
                                        |> Result.bind (
                                            tagOf
                                                [ KMeansOutput.Assignments, "assignments"
                                                  KMeansOutput.Centres, "centres"
                                                  KMeansOutput.Summary, "summary" ]
                                        )
                                        |> Result.map (fun output ->
                                            { GroupBy = groupBy
                                              Features = features
                                              Standardise = standardise
                                              K = k
                                              Restarts = restarts
                                              MaxIterations = maxIterations
                                              Seed = seed
                                              Silhouette = silhouette
                                              Output = output })))))))))

    /// Phase 621 (D76): a `bootstrap` step's members; `cluster` and `level` may be absent.
    let private bootstrapSpecOf (el: JVal) : Result<BootstrapSpec, ColumnError> =
        field "groupBy" el
        |> Result.bind strListOf
        |> Result.bind (fun groupBy ->
            optionalField "cluster" strOf el
            |> Result.bind (fun cluster ->
                field "replicates" el
                |> Result.bind (slotOf intOf "bootstrap replicates")
                |> Result.bind (fun replicates ->
                    field "seed" el
                    |> Result.bind (slotOf seedOf "bootstrap seed")
                    |> Result.bind (fun seed ->
                        field "aggregates" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM aggOf)
                        |> Result.bind (fun aggregates ->
                            optionalField "level" floatOf el
                            |> Result.bind (fun level ->
                                field "output" el
                                |> Result.bind (
                                    tagOf
                                        [ BootstrapOutput.Replicates, "replicates"
                                          BootstrapOutput.Summary, "summary" ]
                                )
                                |> Result.map (fun output ->
                                    { GroupBy = groupBy
                                      Cluster = cluster
                                      Replicates = replicates
                                      Seed = seed
                                      Aggregates = aggregates
                                      Level = level
                                      Output = output })))))))

    /// Phase 852 (`D852.1`): a downsampling's members — `x`, `y` and its count are required, `withheld`
    /// may be absent. `count` names the count's member, and `verb` its slot beside it.
    let private downsampleOf
        (verb: string)
        (count: string)
        (el: JVal)
        : Result<string * string * Slot<int> * string option, ColumnError> =
        field "x" el
        |> Result.bind strOf
        |> Result.bind (fun x ->
            field "y" el
            |> Result.bind strOf
            |> Result.bind (fun y ->
                field count el
                |> Result.bind (slotOf intOf (verb + " " + count))
                |> Result.bind (fun n -> optionalField "withheld" strOf el |> Result.map (fun w -> x, y, n, w))))

    /// A predict step's spec (Phase 597, D56): `fit` (a fit step's members), `model`, `scale` and an
    /// optional `interval`.
    let private predictSpecOf (el: JVal) : Result<PredictSpec, ColumnError> =
        let tag (table: (string * 'a) list) (s: string) : Result<'a, ColumnError> =
            match table |> List.tryFind (fun (t, _) -> t = s) with
            | Some(_, v) -> Ok v
            | None -> Error(WireRefusal.unknownTag (s, table |> List.map fst))

        field "fit" el
        |> Result.bind fitSpecOf
        |> Result.bind (fun fit ->
            field "model" el
            |> Result.bind (fun m ->
                field "from" m
                |> Result.bind strOf
                |> Result.bind (tag [ "training", PredictModel.Training; "coefficients", PredictModel.Coefficients ])
                |> Result.bind (fun from -> field "source" m |> Result.bind ColumnCodec.decodeJson |> Result.map from))
            |> Result.bind (fun model ->
                field "scale" el
                |> Result.bind strOf
                |> Result.bind (tag [ "link", PredictScale.Link; "response", PredictScale.Response ])
                |> Result.bind (fun scale ->
                    match tryField "interval" el with
                    | None -> Ok None
                    | Some i ->
                        field "kind" i
                        |> Result.bind strOf
                        |> Result.bind (
                            tag [ "confidence", IntervalKind.Confidence; "prediction", IntervalKind.Prediction ]
                        )
                        |> Result.bind (fun kind ->
                            field "level" i
                            |> Result.bind (slotOf floatOf "predict level")
                            |> Result.map (fun level -> Some { Kind = kind; Level = level }))
                    |> Result.map (fun interval ->
                        { Fit = fit
                          Model = model
                          Scale = scale
                          Interval = interval }))))

    let decodeTransform (el: JVal) : Result<Transform, ColumnError> =
        // Phase 88 DIDACTIC — a step without `$type` names the op roster (the
        // pilot-3 "pipeline: missing field: $type" class); ambiguity means no
        // coercion, but the error teaches the shape.
        match kindOf el with
        | Error(MissingField "$type") ->
            Error(
                MalformedShape(
                    "a pipeline step is a $type-discriminated op (filter | project | derive | groupBy | join | window | pivot | unpivot | sort | distinct | limit | union | intersect | except | define | fit | predict | kmeans | bootstrap) — this step object has no \"$type\""
                )
            )
        | r ->
            r
            |> Result.bind (fun k ->
                match k with
                | "filter" ->
                    // Phase 89 (lenient-ingest) — the flat filter-step prior:
                    // {"$type":"filter","column":C,"op":O,"param":P|"value":V}
                    // coerces to the canonical nested predicate — exactly one
                    // canonical value, so the coercion is admitted. `pred`
                    // present takes the canonical path untouched.
                    let tryF k =
                        match el with
                        | JObj fields -> fields |> List.tryFind (fun (n, _) -> n = k) |> Option.map snd
                        | _ -> None

                    // Phase 93 — `predicate` aliases `pred` (stretch-wave-2 census).
                    match tryF "pred", tryF "predicate" with
                    | Some _, Some _ ->
                        Error(MalformedShape("give \"pred\" (canonical) or \"predicate\" (alias), not both"))
                    | Some predEl, None
                    | None, Some predEl -> decodeExpr predEl |> Result.map Filter
                    | None, None ->
                        match tryF "column", tryF "op" with
                        | Some colEl, Some opEl ->
                            strOf colEl
                            |> Result.bind (fun col ->
                                strOf opEl
                                |> Result.bind (fun opTag ->
                                    match binOf opTag with
                                    | None ->
                                        Error(
                                            WireRefusal.unknownTag (
                                                opTag,
                                                [ "add"
                                                  "sub"
                                                  "mul"
                                                  "div"
                                                  "mod"
                                                  "eq"
                                                  "ne"
                                                  "lt"
                                                  "le"
                                                  "gt"
                                                  "ge"
                                                  "and"
                                                  "or"
                                                  "contains"
                                                  "startsWith"
                                                  "endsWith" ]
                                            )
                                        )
                                    | Some op ->
                                        match tryF "param", tryF "value" with
                                        | Some pEl, None ->
                                            strOf pEl |> Result.map (fun p -> Filter(Binary(op, Col col, Param p)))
                                        | None, Some vEl ->
                                            (match vEl with
                                             | JStr s -> Ok(Str s)
                                             | JInt i -> Ok(Int i)
                                             | JFloat f -> Ok(Float f)
                                             | JBool b -> Ok(Bool b)
                                             | other ->
                                                 ignore other

                                                 Error(
                                                     MalformedShape(
                                                         "flat filter step: \"value\" must be a scalar (string/int/float/bool)"
                                                     )
                                                 ))
                                            |> Result.map (fun cell -> Filter(Binary(op, Col col, Lit cell)))
                                        | Some _, Some _ ->
                                            Error(
                                                MalformedShape(
                                                    "flat filter step: give exactly ONE of \"param\" (a pipeline param name) or \"value\" (a scalar literal), not both"
                                                )
                                            )
                                        | None, None ->
                                            Error(
                                                MalformedShape(
                                                    "flat filter step: {column, op} needs \"param\" (a pipeline param name) or \"value\" (a scalar literal) as the right-hand side"
                                                )
                                            )))
                        | _ ->
                            Error(
                                MalformedShape(
                                    "a filter step carries \"pred\" (a $type-discriminated expression: binary/col/param/lit/apply) — or the flat short form {\"column\":…,\"op\":…,\"param\":…|\"value\":…}"
                                )
                            )
                | "project" ->
                    // `0.28.0` (D48) — `cols` is the pre-rename spelling, kept as a decode alias;
                    // giving both is the same ambiguity refusal every other aliased member makes.
                    fieldAliased "columns" "cols" el
                    |> Result.bind arrOf
                    |> Result.bind (mapM pairOf)
                    |> Result.map Project
                | "derive" ->
                    field "name" el
                    |> Result.bind strOf
                    |> Result.bind (fun n ->
                        field "expr" el |> Result.bind decodeExpr |> Result.map (fun e -> Derive(n, e)))
                | "groupBy" ->
                    // Phase 92 — `by` (pandas prior) aliases `keys`; `aggregations` aliases `aggs`.
                    fieldAliased "keys" "by" el
                    |> Result.bind strListOf
                    |> Result.bind (fun keys ->
                        fieldAliased "aggs" "aggregations" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM aggOf)
                        |> Result.map (fun aggs -> GroupBy(keys, aggs)))
                | "join" ->
                    field "source" el
                    |> Result.bind ColumnCodec.decodeJson
                    |> Result.bind (fun src ->
                        field "on" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM pairOf)
                        |> Result.bind (fun on ->
                            field "how" el
                            |> Result.bind strOf
                            |> Result.bind (fun hows ->
                                match joinOf hows with
                                | None ->
                                    Error(
                                        WireRefusal.unknownTag (
                                            hows,
                                            [ "inner"; "left"; "right"; "outer"; "semi"; "anti" ]
                                        )
                                    )
                                | Some how -> Ok(Join(src, on, how)))))
                | "window" ->
                    field "partitionBy" el
                    |> Result.bind strListOf
                    |> Result.bind (fun pb ->
                        field "orderBy" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM orderOf)
                        |> Result.bind (fun ob ->
                            field "fn" el
                            |> Result.bind strOf
                            |> Result.bind (fun fns ->
                                // Phase 101 — `ntile` is the one window fn carrying an operand, so
                                // only this decoder (which can see the sibling `"n"` field) builds
                                // it; every other fn is nullary and resolves through `windowOf`.
                                let fnRes =
                                    if fns = "ntile" then
                                        field "n" el |> Result.bind intOf |> Result.map NTile
                                    else
                                        match windowOf fns with
                                        | Some fn -> Ok fn
                                        | None ->
                                            Error(
                                                WireRefusal.unknownTag (
                                                    fns,
                                                    [ "rowNumber"
                                                      "rank"
                                                      "lag"
                                                      "lead"
                                                      "cumulSum"
                                                      "rollingMean"
                                                      "denseRank"
                                                      "competitionRank"
                                                      "ntile"
                                                      "cumulMax"
                                                      "cumulMin"
                                                      "rollingSum" ]
                                                )
                                            )

                                fnRes
                                |> Result.bind (fun fn ->
                                    field "of" el
                                    |> Result.bind strOf
                                    |> Result.bind (fun ofc ->
                                        field "as" el
                                        |> Result.bind strOf
                                        |> Result.map (fun asn ->
                                            Window
                                                { PartitionBy = pb
                                                  OrderBy = ob
                                                  Fn = fn
                                                  Of = ofc
                                                  As = asn }))))))
                | "pivot" ->
                    field "index" el
                    |> Result.bind strListOf
                    |> Result.bind (fun index ->
                        field "on" el
                        |> Result.bind strOf
                        |> Result.bind (fun onc ->
                            field "values" el
                            |> Result.bind strOf
                            |> Result.bind (fun vals ->
                                field "agg" el
                                |> Result.bind strOf
                                |> Result.bind (fun aggs ->
                                    match aggFnOf aggs with
                                    | None ->
                                        Error(
                                            WireRefusal.unknownTag (
                                                aggs,
                                                [ "sum"
                                                  "mean"
                                                  "min"
                                                  "max"
                                                  "count"
                                                  "median"
                                                  "stddev"
                                                  "first"
                                                  "last"
                                                  "countDistinct" ]
                                            )
                                        )
                                    | Some agg ->
                                        Ok(
                                            Pivot
                                                { Index = index
                                                  On = onc
                                                  Values = vals
                                                  Agg = agg }
                                        )))))
                | "unpivot" ->
                    field "idVars" el
                    |> Result.bind strListOf
                    |> Result.bind (fun idv ->
                        field "valueVars" el
                        |> Result.bind strListOf
                        |> Result.map (fun vv -> Unpivot(idv, vv)))
                | "sort" ->
                    // Phase 92 — `keys` (SQL ORDER-BY-list prior) aliases `by`.
                    fieldAliased "by" "keys" el
                    |> Result.bind arrOf
                    |> Result.bind (mapM sortKeyOf)
                    |> Result.map Sort
                | "distinct" -> Ok Distinct
                | "limit" ->
                    // Phase 92 — `count` aliases `n`; an absent `offset` is unambiguously 0.
                    fieldAliased "n" "count" el
                    |> Result.bind (slotOf intOf "limit n")
                    |> Result.bind (fun n ->
                        match tryField "offset" el with
                        | Some o -> slotOf intOf "limit offset" o |> Result.map (fun ofs -> Limit(n, ofs))
                        | None -> Ok(Limit(n, Slot.Lit 0)))
                | "union" -> field "source" el |> Result.bind ColumnCodec.decodeJson |> Result.map Union
                | "intersect" -> field "source" el |> Result.bind ColumnCodec.decodeJson |> Result.map Intersect
                | "except" -> field "source" el |> Result.bind ColumnCodec.decodeJson |> Result.map Except
                | "define" ->
                    field "name" el
                    |> Result.bind strOf
                    |> Result.bind (fun name ->
                        field "params" el
                        |> Result.bind arrOf
                        |> Result.bind (mapM fnParamOf)
                        |> Result.bind (fun ps ->
                            field "body" el
                            |> Result.bind decodeExpr
                            |> Result.map (fun body ->
                                Define
                                    { Name = name
                                      Params = ps
                                      Body = body })))
                | "fit" -> fitSpecOf el |> Result.map Fit
                | "predict" -> predictSpecOf el |> Result.map Predict
                | "kmeans" -> kmeansSpecOf el |> Result.map KMeans
                | "bootstrap" -> bootstrapSpecOf el |> Result.map Bootstrap
                | "lttb" ->
                    downsampleOf "lttb" "threshold" el
                    |> Result.map (fun (x, y, threshold, withheld) ->
                        Lttb
                            { X = x
                              Y = y
                              Threshold = threshold
                              Withheld = withheld })
                | "envelopeBin" ->
                    downsampleOf "envelopeBin" "buckets" el
                    |> Result.map (fun (x, y, buckets, withheld) ->
                        EnvelopeBin
                            { X = x
                              Y = y
                              Buckets = buckets
                              Withheld = withheld })
                | other ->
                    Error(
                        WireRefusal.unknownTag (
                            other,
                            [ "filter"
                              "project"
                              "derive"
                              "groupBy"
                              "join"
                              "window"
                              "pivot"
                              "unpivot"
                              "sort"
                              "distinct"
                              "limit"
                              "union"
                              "intersect"
                              "except"
                              "define"
                              "fit"
                              "predict"
                              "kmeans"
                              "bootstrap"
                              "lttb"
                              "envelopeBin" ]
                        )
                    ))

    /// Encode a pipeline (ordered `Transform list`) to a canonical wire string.
    let encodePipeline (pipeline: Transform list) : string =
        Canonical.write Rendering.CrossHost (JArr(pipeline |> List.map encodeTransform))

    /// Decode a pipeline from a wire string (six-code `ColumnError` envelope; `NotJson` on a
    /// syntax error).
    let decodePipeline (s: string) : Result<Transform list, ColumnError> =
        match WireText.read s with
        | Error m -> Error m
        | Ok(JArr xs) -> mapM decodeTransform xs
        | Ok _ -> Error(MalformedShape "pipeline: expected a JSON array of transform steps")

    /// Decode a pipeline from an already-parsed `JVal` (the `JArr` of step objects) — for a host
    /// that parses the wire with its own JSON reader and bridges to `JVal` (e.g. `Fuaran.UI`'s
    /// decoder converting its `Json` AST). Symmetric with the public `decodeTransform`; the
    /// string-based `decodePipeline` is `Json.parse` ∘ this.
    let decodePipelineJson (el: JVal) : Result<Transform list, ColumnError> =
        match el with
        | JArr xs -> mapM decodeTransform xs
        | _ -> Error(MalformedShape "pipeline: expected a JSON array of transform steps")

    /// The `Corpus.Codec` over a pipeline — string-error decode, so the algebra plugs into the
    /// conformance corpus tooling.
    let pipelineCodec: Corpus.Codec<Transform list> =
        { Encode = encodePipeline
          Decode = fun s -> decodePipeline s |> Result.mapError ColumnCodec.errorString }
