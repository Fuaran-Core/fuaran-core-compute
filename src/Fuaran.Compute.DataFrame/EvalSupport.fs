namespace Fuaran.Compute

open Fuaran.Core
// This namespace again, last: the files before this one declare names the opens above also carry (an
// `EvalError` case is a `QueryError` one where a host compiles the substrate's sources beside these), and a
// declaration took precedence over an open while the two shared one file (Phase 736, `D736.1`).
open Fuaran.Compute

// What the reference evaluator and the files after it stand on: the error envelope (`EvalError`), the interpolated
// curves (`Interpolation`), named-function expansion (`FnDef`), the change description an incremental evaluation
// reads (`Change`), row-major access to a table (`RowAccess`), the pinned decimal arithmetic (`DecimalArith`) and
// upper and lower case by the fixed table (`TextCase`).
// All but `TextCase` moved out of `DataFrame.fs` unchanged by Phase 736 (`D736.1`). After `Algebra.fs`, whose types the envelope, the
// curves, the expansion and the decimal rounding read; before `DataFrame.fs`, which reads all of them but
// `RowAccess` (`Delta.fs` and `Incremental.fs` read that one).

/// The reference evaluator's recoverable error envelope — names the failure, enumerates the
/// alternatives where a closed set is expected (GP5).
type EvalError =
    | UnknownColumn of name: string * available: string list
    | TypeError of detail: string
    | AggError of detail: string
    | JoinError of detail: string
    | ArityError of fn: string * expected: int * got: int
    | UnresolvedSource of ref: string
    /// An integer operation (`Add`/`Sub`/`Mul`/`Mod`/`Sum`) or a `Float`→`Int` cast produced a value
    /// outside the `int32` range. The pinned evaluator names it rather than wrapping silently — a
    /// two's-complement wrap diverges between the .NET and JS hosts, breaking three-host parity.
    | OverflowError of detail: string
    /// A `ColExpr.Param` referenced no binding in the evaluation environment (Phase 77). Names the
    /// missing param and enumerates the bound names (GP5) so a host can report or repair. Strict-Core:
    /// the reference evaluator never guesses a default — lenient "unset ⇒ no constraint" is host policy
    /// (prune the step via `Transform.paramsOf` before evaluating).
    | UnboundParam of name: string * bound: string list
    /// A `ColExpr.Now` reached evaluation with no clock pinned (Phase 125). Names the grain that
    /// was asked for. Strict-Core, and the exact analogue of `UnboundParam`: the reference
    /// evaluator never reads a host clock of its own, because an answer that depends on when the
    /// pipeline ran is not reproducible and not comparable across hosts. Pin one with
    /// `DataFrame.evalPipelineAt` (or `Transform.substituteNow` before evaluating).
    | UnpinnedClock of grain: NowGrain
    /// Two units met where the rule requires one (Phase 429, `DECISIONS.md` D29): an addition, a
    /// subtraction, a comparison, a `Coalesce` / `Case` / `Least` / `Greatest` / `InList` across
    /// two stated units that are not one unit (a different scale of one dimension included — `km`
    /// beside `m` is refused until converted), a `Convert` between two dimensions, a join key pair,
    /// or a set-op column pair. Names the STEP (`derive 'speed'`, `filter`, `join key 'a' = 'b'`,
    /// `union column 'x'`), the EXPRESSION the two units met in, and both units by their canonical
    /// text. Static: it is decided over the step's schema before any row is read, so an empty frame
    /// is refused exactly as a full one.
    | UnitMismatch of step: string * expr: ColExpr * left: string * right: string
    /// A pipeline's named functions refused at registration (Phase 596, `DECISIONS.md` D48): a call
    /// of a name no `Define` gives (`detail` enumerates the defined names), two definitions of one
    /// name, a parameter named twice, a body that reads a column, an `Arg` naming no parameter of
    /// its definition, an `Arg` outside any definition, or a `Call` that reached evaluation
    /// unexpanded. Names the function. A wrong argument count is the existing `ArityError`.
    | FunctionError of name: string * detail: string
    /// A pipeline's functions call one another in a cycle (Phase 596, D48), so expansion would not
    /// terminate: refused at registration, naming the cycle in call order, first name repeated last.
    | RecursiveFunction of cycle: string list
    /// An expression whose expansion would exceed the bound (Phase 596, D48: `FnDef.maxExpandedNodes`
    /// nodes), refused at registration before the expansion is built. Names where — the step, or
    /// the function whose expanded body alone exceeds it — and the bound.
    | ExpansionTooLarge of at: string * bound: int
    /// An `Interpolate`'s knots break the rule (Phase 596, D48): fewer than two, an `x` that does
    /// not strictly increase, or a coordinate that is not finite. Static: refused when the step
    /// resolves, before any row is read, so an empty frame is refused exactly as a full one.
    | InvalidKnots of detail: string
    /// A `Fit` whose family and link this version does not evaluate (Phase 592, D53): every pairing but
    /// `Gaussian` under `Identity` and, since Phase 595, `Poisson` and `Gamma` under `Log` is typed in
    /// `FitSpec` and refused here by name, before any row is read. Names both by their wire spellings.
    | UnsupportedFit of family: string * link: string
    /// A `Fit` refused (Phase 592, D53): a spec that cannot be fitted as written (no design column, a
    /// term named twice, an output column that already exists, a predictor of a type the bridge does
    /// not code, a ridge penalty or a control out of range, a positive ridge penalty under a family but
    /// `Gaussian`), a row the bridge refuses (a non-finite response, term or offset, a negative or
    /// non-finite weight, a response outside its family's range), naming the step's input row, or an
    /// IRLS fit that did not converge (Phase 595). A mean that leaves its range is the separation
    /// `OverflowError`.
    | FitError of detail: string
    /// A `KMeans` refused (Phase 621, D76): a spec that cannot be clustered as written (`k` below two,
    /// no feature, a feature named twice, a restart or pass bound below one, an output column that
    /// already exists), a row whose feature is null or not finite, naming the step's input row, or a
    /// group with fewer rows than `k`, naming the group.
    | KMeansError of detail: string
    /// A `Bootstrap` refused (Phase 621, D76): a spec that cannot be resampled as written (no
    /// replicate, no aggregate, a level outside `(0, 1)`, an output name stated twice), a null in the
    /// cluster column, naming the row, or a replicate whose aggregate a summary cannot state, naming
    /// the group, the replicate and the aggregate.
    | BootstrapError of detail: string
    /// An `Lttb` or an `EnvelopeBin` refused (Phase 852, `D852.1`): a threshold below three or a bucket
    /// count below one, decided before any row is read, or a row whose ordering value decreases or whose
    /// ordering or series value is not finite, naming the step's input row.
    | DownsampleError of detail: string

/// Derivations over an `EvalError` (Phase 743).
[<RequireQualifiedAccess>]
module EvalError =

    /// The error's discriminator (Phase 743, `D743.1`): its case's name, exactly as this file spells it
    /// (`"UnknownColumn"`, `"KMeansError"`), and nothing else, so it names no column, no value and no
    /// detail and is safe to log or to carry as a halt reason. A rename of a case is a change of this
    /// string, which the suite pins case by case. Total over the closed `EvalError` with no catch-all:
    /// an error this file adds is named here or the package does not compile.
    let kind (e: EvalError) : string =
        match e with
        | UnknownColumn _ -> "UnknownColumn"
        | TypeError _ -> "TypeError"
        | AggError _ -> "AggError"
        | JoinError _ -> "JoinError"
        | ArityError _ -> "ArityError"
        | UnresolvedSource _ -> "UnresolvedSource"
        | OverflowError _ -> "OverflowError"
        | UnboundParam _ -> "UnboundParam"
        | UnpinnedClock _ -> "UnpinnedClock"
        | UnitMismatch _ -> "UnitMismatch"
        | FunctionError _ -> "FunctionError"
        | RecursiveFunction _ -> "RecursiveFunction"
        | ExpansionTooLarge _ -> "ExpansionTooLarge"
        | InvalidKnots _ -> "InvalidKnots"
        | UnsupportedFit _ -> "UnsupportedFit"
        | FitError _ -> "FitError"
        | KMeansError _ -> "KMeansError"
        | BootstrapError _ -> "BootstrapError"
        | DownsampleError _ -> "DownsampleError"

/// A curve prepared once per step (Phase 596, `DECISIONS.md` D48): the knots as arrays, and for a
/// monotone cubic the tangent at every knot under the pinned slope rule.
type internal PreparedCurve =
    {
        Xs: float[]
        Ys: float[]
        /// The tangent at each knot (`InterpKind.MonotoneCubic` only; empty for the other kinds).
        Slopes: float[]
        Kind: InterpKind
        Outside: InterpOutside
    }

/// `ColExpr.Interpolate`'s arithmetic (Phase 596, D48) — one definition, read by the reference
/// evaluator and the compiled form alike. Every value is computed from IEEE additions,
/// subtractions, multiplications, divisions and comparisons in the order written here, so the bytes
/// are the same on every host; no square root, no fused multiply-add, no host library function.
[<RequireQualifiedAccess>]
module internal Interpolation =

    let private finite (v: float) =
        not (System.Double.IsNaN v || System.Double.IsInfinity v)

    /// The knot rule: at least two knots; every coordinate finite; `x` strictly increasing; and every
    /// gap, rise and secant finite, so no arithmetic below meets an infinity the knots did not state.
    let validate (knots: (float * float) list) : Result<unit, EvalError> =
        let xs = knots |> List.map fst |> Array.ofList
        let ys = knots |> List.map snd |> Array.ofList
        let n = xs.Length

        let refused (detail: string) =
            Error(InvalidKnots("interpolate: " + detail))

        if n < 2 then
            refused (string n + " knot(s); a curve needs at least two")
        else
            let rec check k =
                if k = n then
                    Ok()
                elif not (finite xs[k] && finite ys[k]) then
                    refused ("knot " + string k + " is not finite")
                elif k > 0 && not (xs[k] > xs[k - 1]) then
                    refused (
                        "knot "
                        + string k
                        + "'s x does not strictly increase on knot "
                        + string (k - 1)
                        + "'s"
                    )
                elif
                    k > 0
                    && not (
                        finite (xs[k] - xs[k - 1])
                        && finite (ys[k] - ys[k - 1])
                        && finite ((ys[k] - ys[k - 1]) / (xs[k] - xs[k - 1]))
                    )
                then
                    refused (
                        "the segment from knot "
                        + string (k - 1)
                        + " to knot "
                        + string k
                        + " overflows"
                    )
                else
                    check (k + 1)

            check 0

    /// The Fritsch–Carlson tangents (D48's slope rule, pinned): the secant `d` of every segment; at
    /// the two ends the end segment's secant, and at an interior knot the mean of its two secants
    /// where they share a strict sign and zero otherwise; then, segment by segment from the left, a
    /// flat segment sets both its tangents to zero, and a tangent more than three times its
    /// segment's secant is brought down to three times it — the square of Fritsch and Carlson's
    /// monotonicity region, which needs no square root.
    let private slopes (xs: float[]) (ys: float[]) : float[] =
        let n = xs.Length
        let d = Array.init (n - 1) (fun k -> (ys[k + 1] - ys[k]) / (xs[k + 1] - xs[k]))
        let m: float[] = Array.zeroCreate n
        m[0] <- d[0]
        m[n - 1] <- d[n - 2]

        for k in 1 .. n - 2 do
            m[k] <-
                if (d[k - 1] > 0.0 && d[k] > 0.0) || (d[k - 1] < 0.0 && d[k] < 0.0) then
                    (d[k - 1] + d[k]) / 2.0
                else
                    0.0

        for k in 0 .. n - 2 do
            if d[k] = 0.0 then
                m[k] <- 0.0
                m[k + 1] <- 0.0
            else
                if m[k] / d[k] > 3.0 then
                    m[k] <- 3.0 * d[k]

                if m[k + 1] / d[k] > 3.0 then
                    m[k + 1] <- 3.0 * d[k]

        m

    /// The curve, once per step: the knots checked and, for a monotone cubic, the tangents computed.
    let prepare
        (knots: (float * float) list)
        (kind: InterpKind)
        (outside: InterpOutside)
        : Result<PreparedCurve, EvalError> =
        validate knots
        |> Result.map (fun () ->
            let xs = knots |> List.map fst |> Array.ofList
            let ys = knots |> List.map snd |> Array.ofList

            { Xs = xs
              Ys = ys
              Slopes =
                match kind with
                | InterpKind.MonotoneCubic -> slopes xs ys
                | InterpKind.Linear
                | InterpKind.Step -> [||]
              Kind = kind
              Outside = outside })

    /// The largest `k` with `xs[k] <= x`, for `xs[0] <= x <= xs[last]`.
    let private segment (xs: float[]) (x: float) : int =
        let mutable lo = 0
        let mutable hi = xs.Length - 1

        while lo < hi do
            let mid = (lo + hi + 1) / 2

            if xs[mid] <= x then lo <- mid else hi <- mid - 1

        lo

    /// The curve at `x`: `None` where the answer is `Null` (an operand outside the knots under
    /// `InterpOutside.Null`). A knot's own `x` answers its own `y` exactly; a NaN answers NaN.
    let at (c: PreparedCurve) (x: float) : float option =
        let last = c.Xs.Length - 1

        if System.Double.IsNaN x then
            Some nan
        elif x < c.Xs[0] || x > c.Xs[last] then
            match c.Outside with
            | InterpOutside.Null -> None
            | InterpOutside.Clamp -> Some(if x < c.Xs[0] then c.Ys[0] else c.Ys[last])
        else
            let k = segment c.Xs x

            if x = c.Xs[k] then
                Some c.Ys[k]
            else
                let x0 = c.Xs[k]
                let x1 = c.Xs[k + 1]
                let y0 = c.Ys[k]
                let y1 = c.Ys[k + 1]

                match c.Kind with
                | InterpKind.Step -> Some y0
                | InterpKind.Linear -> Some(y0 + (y1 - y0) * ((x - x0) / (x1 - x0)))
                | InterpKind.MonotoneCubic ->
                    let h = x1 - x0
                    let t = (x - x0) / h
                    let d = (y1 - y0) / h
                    let m0 = c.Slopes[k]
                    let m1 = c.Slopes[k + 1]
                    let c2 = 3.0 * d - 2.0 * m0 - m1
                    let c3 = m0 + m1 - 2.0 * d
                    let y = y0 + h * (t * (m0 + t * (c2 + t * c3)))
                    // The cubic lies between its two knots' values on a monotone segment; the clamp
                    // removes only a rounding overshoot, so the curve never steps past its knots.
                    let lo = min y0 y1
                    let hi = max y0 y1

                    Some(
                        if y < lo then lo
                        elif y > hi then hi
                        else y
                    )

/// Named functions over a pipeline (Phase 596, `DECISIONS.md` D48): registration and inline
/// expansion. A pipeline's `Transform.Define` steps are its functions; `expand` checks them and every
/// call, then replaces every `ColExpr.Call` with the callee's body — each `Arg` replaced by the call's
/// argument, or the parameter's default — and drops the definitions. What evaluates is the
/// expanded pipeline, so a call means exactly its body: its typing, units, exactness and incremental
/// behaviour are the body's, and nothing new reaches the evaluator.
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module FnDef =

    /// The bound on an expanded expression (D48): §21.8's 512 nodes per expression, the limit the
    /// proof model states as `Limits.max_expr_nodes`. A call is refused where its expansion would
    /// exceed it, so a function never builds an expression the specification refuses, and the size is
    /// computed from the definitions before any expansion is built — an exponential nest is refused
    /// in time linear in its text.
    let internal maxExpandedNodes = 512

    /// Every immediate sub-expression, left to right.
    let private children (e: ColExpr) : ColExpr list =
        match e with
        | Col _
        | Lit _
        | Param _
        | Now _
        | Arg _ -> []
        | Binary(_, a, b)
        | Quotient(a, b, _) -> [ a; b ]
        | Not x
        | IsNull x
        | Cast(_, x)
        | InParam(x, _)
        | Rounded(x, _)
        | Convert(x, _)
        | Interpolate(x, _, _, _)
        | InterpolateParam(x, _, _, _)
        | InterpolateBound(x, _, _, _, _) -> [ x ]
        | Coalesce xs
        | ApplyFn(_, xs)
        | Call(_, xs) -> xs
        | Case(cases, els) -> (cases |> List.collect (fun (w, t) -> [ w; t ])) @ [ els ]
        | InList(x, items) -> x :: items

    /// Every node, pre-order.
    let rec private nodes (e: ColExpr) : ColExpr list = e :: (children e |> List.collect nodes)

    let rec private firstError (checks: (unit -> Result<unit, EvalError>) list) : Result<unit, EvalError> =
        match checks with
        | [] -> Ok()
        | c :: rest ->
            match c () with
            | Ok() -> firstError rest
            | Error e -> Error e

    /// The calls in an expression against the definitions: each names one, with an argument count
    /// it admits — at most one per parameter, and one for every parameter up to the last that has
    /// no default.
    let private checkCalls (defs: Map<string, FnDef>) (e: ColExpr) : Result<unit, EvalError> =
        nodes e
        |> List.choose (function
            | Call(name, args) -> Some(name, List.length args)
            | _ -> None)
        |> List.map (fun (name, got) ->
            fun () ->
                match Map.tryFind name defs with
                | None ->
                    Error(
                        FunctionError(
                            name,
                            "a call names no definition; defined: "
                            + String.concat ", " (defs |> Map.toList |> List.map fst)
                        )
                    )
                | Some fd ->
                    let total = List.length fd.Params

                    let required =
                        fd.Params
                        |> List.mapi (fun i p -> if Option.isNone p.Default then i + 1 else 0)
                        |> List.fold max 0

                    if got > total then
                        Error(ArityError(name, total, got))
                    elif got < required then
                        Error(ArityError(name, required, got))
                    else
                        Ok())
        |> firstError

    /// One definition's own text: its parameters named once each, and a body that reads no column
    /// and only its own parameters.
    let private checkDefinition (fd: FnDef) : Result<unit, EvalError> =
        let names = fd.Params |> List.map (fun p -> p.Name)

        let repeated =
            names |> List.countBy id |> List.tryFind (fun (_, c) -> c > 1) |> Option.map fst

        match repeated with
        | Some p -> Error(FunctionError(fd.Name, "parameter '" + p + "' is named twice"))
        | None ->
            nodes fd.Body
            |> List.tryPick (function
                | Col c ->
                    Some(
                        FunctionError(
                            fd.Name,
                            "the body reads column '" + c + "'; a body reads its parameters through Arg"
                        )
                    )
                | Arg a when not (List.contains a names) ->
                    Some(
                        FunctionError(
                            fd.Name,
                            "Arg '" + a + "' names no parameter; parameters: " + String.concat ", " names
                        )
                    )
                | _ -> None)
            |> Option.map Error
            |> Option.defaultValue (Ok())

    /// The call graph's first cycle, in definition order: the names in call order, the first repeated
    /// last. Every name a body calls is defined (checked first).
    let private cycle (order: FnDef list) (defs: Map<string, FnDef>) : string list option =
        let callees (name: string) =
            nodes defs[name].Body
            |> List.choose (function
                | Call(n, _) -> Some n
                | _ -> None)
            |> List.distinct

        // Depth-first from each definition; `path` is the chain from the root, nearest last.
        let rec visit (path: string list) (finished: Set<string>) (name: string) : Result<Set<string>, string list> =
            if List.contains name path then
                let from = path |> List.findIndex ((=) name)
                Error((path |> List.skip from) @ [ name ])
            elif finished.Contains name then
                Ok finished
            else
                let rec over fin =
                    function
                    | [] -> Ok(Set.add name fin)
                    | c :: rest ->
                        match visit (path @ [ name ]) fin c with
                        | Ok fin' -> over fin' rest
                        | Error cyc -> Error cyc

                over finished (callees name)

        let rec roots fin =
            function
            | [] -> None
            | (fd: FnDef) :: rest ->
                match visit [] fin fd.Name with
                | Ok fin' -> roots fin' rest
                | Error cyc -> Some cyc

        roots Set.empty order

    /// The size of an expression once expanded, as `constant + Σ coefficient(p) · size(argument p)`
    /// over the enclosing definition's parameters — linear because an argument is substituted
    /// whole wherever its parameter is read. Every number saturates one past the bound, which is all
    /// a refusal needs to know, so no nest, however deep, overflows the arithmetic.
    type private Size =
        { Const: int64
          Coeffs: Map<string, int64> }

    let private cap = int64 maxExpandedNodes + 1L

    let private sat (v: int64) = if v > cap then cap else v

    let private sizeAdd (a: Size) (b: Size) : Size =
        { Const = sat (a.Const + b.Const)
          Coeffs =
            (a.Coeffs, b.Coeffs)
            ||> Map.fold (fun acc k v -> acc |> Map.add k (sat (v + (Map.tryFind k acc |> Option.defaultValue 0L)))) }

    let private sizeScale (k: int64) (a: Size) : Size =
        { Const = sat (k * a.Const)
          Coeffs = a.Coeffs |> Map.map (fun _ v -> sat (k * v)) }

    let private one: Size = { Const = 1L; Coeffs = Map.empty }

    /// An expression's size over its enclosing definition's parameters, given each callee's own
    /// size over ITS parameters (`known`, filled callee first).
    let rec private sizeOf (defs: Map<string, FnDef>) (known: Map<string, Size>) (e: ColExpr) : Size =
        match e with
        | Arg a ->
            { Const = 0L
              Coeffs = Map.ofList [ a, 1L ] }
        | Call(name, args) ->
            let fd = defs[name]
            let s = known[name]

            fd.Params
            |> List.mapi (fun i p ->
                let argSize =
                    match List.tryItem i args with
                    | Some a -> sizeOf defs known a
                    // A default is one node: a literal or a param.
                    | None -> one

                sizeScale (Map.tryFind p.Name s.Coeffs |> Option.defaultValue 0L) argSize)
            |> List.fold sizeAdd { Const = s.Const; Coeffs = Map.empty }
        | _ -> children e |> List.map (sizeOf defs known) |> List.fold sizeAdd one

    /// A size with every argument one node — the expanded size of a body on its own.
    let private alone (s: Size) : int64 =
        s.Coeffs |> Map.fold (fun acc _ v -> sat (acc + v)) s.Const

    let rec private hasCalls (e: ColExpr) : bool =
        match e with
        | Call _
        | Arg _ -> true
        | _ -> children e |> List.exists hasCalls

    /// The expansion itself, over checked definitions: `bindings` maps the enclosing definition's
    /// parameters to their (already expanded) arguments.
    let rec private inline' (defs: Map<string, FnDef>) (bindings: Map<string, ColExpr>) (e: ColExpr) : ColExpr =
        let go = inline' defs bindings

        match e with
        | Col _
        | Lit _
        | Param _
        | Now _ -> e
        | Arg a -> bindings[a]
        | Call(name, args) ->
            let fd = defs[name]
            let args' = args |> List.map go

            let bound =
                fd.Params
                |> List.mapi (fun i p ->
                    p.Name,
                    match List.tryItem i args' with
                    | Some a -> a
                    | None ->
                        match p.Default with
                        | Some(Slot.Lit c) -> Lit c
                        | Some(Slot.Param n) -> Param n
                        // Unreachable over a checked call: the arity check refused it.
                        | None -> Lit Null)
                |> Map.ofList

            inline' defs bound fd.Body
        | Binary(op, a, b) -> Binary(op, go a, go b)
        | Not x -> Not(go x)
        | Coalesce xs -> Coalesce(List.map go xs)
        | Case(cases, els) -> Case(cases |> List.map (fun (w, t) -> go w, go t), go els)
        | Cast(ty, x) -> Cast(ty, go x)
        | ApplyFn(fn, xs) -> ApplyFn(fn, List.map go xs)
        | InList(x, items) -> InList(go x, List.map go items)
        | IsNull x -> IsNull(go x)
        | InParam(x, n) -> InParam(go x, n)
        | Quotient(a, b, r) -> Quotient(go a, go b, r)
        | Rounded(x, r) -> Rounded(go x, r)
        | Convert(x, u) -> Convert(go x, u)
        | Interpolate(x, knots, kind, outside) -> Interpolate(go x, knots, kind, outside)
        | InterpolateParam(x, n, kind, outside) -> InterpolateParam(go x, n, kind, outside)
        | InterpolateBound(x, n, v, kind, outside) -> InterpolateBound(go x, n, v, kind, outside)

    /// Callee first: every definition's size over its parameters, refusing one whose body alone
    /// expands past the bound. The call graph is acyclic (checked first), so every pass sizes one.
    let rec private sized
        (defs: Map<string, FnDef>)
        (known: Map<string, Size>)
        (pending: FnDef list)
        : Result<Map<string, Size>, EvalError> =
        match pending with
        | [] -> Ok known
        | _ ->
            let ready, waiting =
                pending
                |> List.partition (fun fd ->
                    nodes fd.Body
                    |> List.forall (function
                        | Call(n, _) -> known.ContainsKey n
                        | _ -> true))

            let rec add known' =
                function
                | [] -> sized defs known' waiting
                | (fd: FnDef) :: rest ->
                    let s = sizeOf defs known' fd.Body

                    if alone s > int64 maxExpandedNodes then
                        Error(ExpansionTooLarge("function '" + fd.Name + "'", maxExpandedNodes))
                    else
                        add (Map.add fd.Name s known') rest

            add known ready

    /// One step expression's checks: no `Arg` outside a body, every call admitted, and the expansion
    /// within the bound.
    let private checkStep
        (defs: Map<string, FnDef>)
        (known: Map<string, Size>)
        (at: string)
        (e: ColExpr)
        : Result<unit, EvalError> =
        match
            nodes e
            |> List.tryPick (function
                | Arg a -> Some a
                | _ -> None)
        with
        | Some a -> Error(FunctionError(a, "Arg read in a step, outside any function body (" + at + ")"))
        | None ->
            checkCalls defs e
            |> Result.bind (fun () ->
                if hasCalls e && (sizeOf defs known e).Const > int64 maxExpandedNodes then
                    Error(ExpansionTooLarge(at, maxExpandedNodes))
                else
                    Ok())

    /// Register the pipeline's functions and expand every call (Phase 596, D48). Refused, at the
    /// first failure in this order: a name defined twice, a definition's own text (`FunctionError`:
    /// a parameter named twice, a body reading a column or an `Arg` naming no parameter), a call
    /// naming no definition (`FunctionError`) or passing too many or too few arguments
    /// (`ArityError`), a cycle in the call graph (`RecursiveFunction`), a definition whose body
    /// alone expands past the bound (`ExpansionTooLarge`), and then, step by step, an `Arg` outside
    /// any body (`FunctionError`), a call refused as above, or an expansion past the bound
    /// (`ExpansionTooLarge`). Answered: the pipeline with every `Define` removed and every `Call`
    /// replaced, which a pipeline with neither is unchanged by. Pure and total: nothing evaluates,
    /// and every other refusal a step can make is still the step's own, at evaluation.
    let expand (pipeline: Transform list) : Result<Transform list, EvalError> =
        let order =
            pipeline
            |> List.choose (function
                | Define fd -> Some fd
                | _ -> None)

        let stepExprs =
            pipeline
            |> List.collect (function
                | Filter p -> [ "filter", p ]
                | Derive(name, e) -> [ "derive '" + name + "'", e ]
                // Phase 592: a fit's terms and offset are expressions of the step like any other.
                | Fit spec -> FitSpec.exprs spec |> List.map (fun e -> "fit", e)
                | Predict spec -> FitSpec.exprs spec.Fit |> List.map (fun e -> "predict", e)
                | KMeans spec -> KMeansSpec.exprs spec |> List.map (fun e -> "kmeans", e)
                | _ -> [])


        if List.isEmpty order && not (stepExprs |> List.exists (snd >> hasCalls)) then
            Ok pipeline
        else
            let duplicate =
                order |> List.countBy (fun fd -> fd.Name) |> List.tryFind (fun (_, c) -> c > 1)

            match duplicate with
            | Some(name, _) -> Error(FunctionError(name, "defined twice"))
            | None ->
                let defs = order |> List.map (fun fd -> fd.Name, fd) |> Map.ofList

                firstError (
                    (order |> List.map (fun fd () -> checkDefinition fd))
                    @ (order |> List.map (fun fd () -> checkCalls defs fd.Body))
                )
                |> Result.bind (fun () ->
                    match cycle order defs with
                    | Some cyc -> Error(RecursiveFunction cyc)
                    | None -> Ok())
                |> Result.bind (fun () -> sized defs Map.empty order)
                |> Result.bind (fun known ->
                    stepExprs
                    |> List.map (fun (at, e) () -> checkStep defs known at e)
                    |> firstError)
                |> Result.map (fun () ->
                    pipeline
                    |> List.choose (fun t ->
                        match t with
                        | Define _ -> None
                        | Filter p -> Some(Filter(inline' defs Map.empty p))
                        | Derive(name, e) -> Some(Derive(name, inline' defs Map.empty e))
                        | Fit spec -> Some(Fit(FitSpec.mapExprs (inline' defs Map.empty) spec))
                        | Predict spec -> Some(Predict(PredictSpec.mapExprs (inline' defs Map.empty) spec))
                        | KMeans spec -> Some(KMeans(KMeansSpec.mapExprs (inline' defs Map.empty) spec))
                        | other -> Some other))

/// A description of what changed in a source table between a prior evaluation and now (Phase 34) — the
/// input to the incremental `DataFrame.evalFrom`. `ColumnValuesChanged` = the cells of one existing
/// column changed (schema + row count unchanged); `RowsAppended` = rows added; `SchemaChanged` = a
/// structural change (carries the `Schema.diff` from Phase 33); `FullChange` = an opaque / wholesale
/// change. A columnar op maps to one of these (`ColumnOps.changeOf`), so an edit-stream drives
/// incremental re-evaluation.
type Change =
    | ColumnValuesChanged of column: string
    | RowsAppended
    | SchemaChanged of SchemaDelta
    | FullChange

/// Row-major access to a columnar table, in ONE pass over the column lists (Phase 206).
///
/// A table stores cells COLUMN-major, and every consumer that wants rows — the reference
/// evaluator's frame, the delta's row tokens, the incremental seam's per-row work units — used to
/// ask for them one index at a time through `Column.cell i c`. That is `List.item` over a linked
/// list, so each cell read walks the column from its head and reading the whole table costs
/// O(rows² × cols). It is why a ten-fold source cost a hundred-fold time, and why the incremental
/// seam evaluated one row expression out of ten thousand and still finished AFTER the full
/// evaluation it replaces.
///
/// Nothing about the representation forced it. The cells are already in row order inside each
/// column, so a row-major view is a TRANSPOSE, and a transpose is linear. The arrays below are the
/// transpose's working storage and never leave this assembly: `Column.Cells` is still a `Cell list`,
/// no public signature moves, and every result is the one the per-index reads produced.
///
/// Internal rather than public, deliberately. This is an access STRATEGY, not a contract — a
/// published helper would commit the packages to it, and a host that stores its columns some other
/// way has no use for it. One implementation for the three files of this package, which is also why
/// it lives here rather than as three private copies.
module internal RowAccess =

    /// Each schema column's cells as an array of exactly `Table.rowCount` entries, in schema order.
    ///
    /// Short and absent columns are padded with `Null`, which is exactly what the per-index reads
    /// answered: `Column.cell` is total and returns `Null` past the end, and a name the table does
    /// not carry resolved to `Null` at every row. The padding is therefore not a new policy — it is
    /// the old one, paid once per column instead of once per cell.
    let columns (t: Table) : Cell[] list =
        let n = Table.rowCount t

        t.Schema
        |> List.map (fun field ->
            match Table.tryColumn field.Name t with
            | Some c ->
                let a = List.toArray (Column.toCells c)

                if a.Length = n then
                    a
                else
                    Array.init n (fun i -> if i < a.Length then a[i] else Null)
            | None -> Array.create n Null)

    /// Every row of the table, in row order — the transpose. Each row is an ARRAY of the schema's
    /// width (Phase 263), so a consumer that reads a cell by its column index pays one load for it
    /// rather than a walk down a row list. The arrays are fresh, and no reader in this assembly
    /// writes into one it did not allocate itself: a derived row is a copy.
    let rows (t: Table) : Cell[] list =
        let cols = columns t |> List.toArray
        let n = Table.rowCount t
        [ for i in 0 .. n - 1 -> cols |> Array.map (fun a -> a[i]) ]

/// Exact arithmetic over decimal text (Phase 277) — what the evaluator computes a `Decimal` cell's
/// `Sub`, `Mul`, `Mod`, negation, `Abs`, `Floor`, `Ceil`, `Round`, `Quotient` and `Rounded` with. The column layer's
/// `DecimalText` owns the canonical form, the order and the sum (Core `DECISIONS.md` D72 K7); this
/// is the rest of the arithmetic, which that record names the evaluator's.
///
/// Every value is held as `(negative, magnitude digits, scale)` — the number `±digits × 10^-scale`,
/// the digits a string with no leading zero (a lone `0` for zero) — and every answer is written in
/// the canonical form, so the evaluator only ever emits canonical text. The digits are strings, so
/// nothing is rounded; and no host `decimal`, whose range differs by host. FSharp.Core only,
/// Fable-clean.
///
/// A decimal holds at most `maxDigits` digits (Phase 827, D827.1). An operand past it is refused before
/// any digit is computed with, for a product and a quotient cost the square of the length; an answer
/// past it is refused as the operand is.
///
/// `Add`, `Sub`, `Mul`, `Mod`, negation and `Abs` are CLOSED over finite decimals and exact. A
/// quotient is not (a third has no finite expansion), and neither is a value brought to fewer
/// places, so the ONE rounding kernel — `quantize` and `divide`, both over `roundQuotient` — takes a
/// `RoundingMode` and a scale. The modes are values; no mode is spelled here.
[<RequireQualifiedAccess>]
module internal DecimalArith =

    /// Why an operation has no answer.
    [<RequireQualifiedAccess>]
    type Refusal =
        /// An operand is not decimal text.
        | NotDecimal
        /// An operand has `digits` digits, more than `maxDigits` (Phase 827).
        | OperandPastLimit of digits: int
        /// The exact answer has `digits` digits, more than `maxDigits` (Phase 827).
        | AnswerPastLimit of digits: int

    /// The most digits a decimal holds (Phase 827, D827.1), counted over its canonical text: the sign and
    /// the point are free, and a lone integer `0` is a digit. It is the reference's own number
    /// (`DecimalText.maxDigits`, Core `0.50.0`) and becomes that name when the pin reaches it.
    let maxDigits: int = 4096

    /// The largest scale a `Rounding` may name. A quotient is computed to the scale it
    /// names, one digit at a time, so the bound is a resource limit rather than a statement about
    /// decimals — a scale a pipeline cannot have meant would otherwise cost what it names.
    let maxScale: int = 1000

    let private isZeroDigits (d: string) : bool = d |> Seq.forall (fun c -> c = '0')

    /// Strip leading zeros, keeping a lone `0`.
    let private trimLeading (d: string) : string =
        let t = d.TrimStart '0'
        if t.Length = 0 then "0" else t

    /// The digits of a canonical text.
    let private digitCount (canonical: string) : int =
        canonical.Length
        - (if canonical.StartsWith "-" then 1 else 0)
        - (if canonical.Contains "." then 1 else 0)

    /// Is `s` decimal text of more than `maxDigits` digits? A text no longer than the limit is not,
    /// unread.
    let isPastLimit (s: string) : bool =
        s.Length > maxDigits
        && (match DecimalText.tryCanonical s with
            | Some c -> digitCount c > maxDigits
            | None -> false)

    /// An operand in canonical form, or why it is not one.
    let canonical (s: string) : Result<string, Refusal> =
        match DecimalText.tryCanonical s with
        | None -> Error Refusal.NotDecimal
        | Some c when c.Length > maxDigits && digitCount c > maxDigits -> Error(Refusal.OperandPastLimit(digitCount c))
        | Some c -> Ok c

    /// A canonical text as an answer: itself, or its refusal past the limit.
    let judged (canonical: string) : Result<string, Refusal> =
        if canonical.Length > maxDigits && digitCount canonical > maxDigits then
            Error(Refusal.AnswerPastLimit(digitCount canonical))
        else
            Ok canonical

    /// `(negative, digits, scale)` of a canonical text.
    let private split (c: string) : bool * string * int =
        let negative = c.StartsWith "-"
        let body = if negative then c.Substring 1 else c
        let dot = body.IndexOf '.'

        if dot < 0 then
            negative, body, 0
        else
            negative, trimLeading (body.Substring(0, dot) + body.Substring(dot + 1)), body.Length - dot - 1

    let private read (s: string) : Result<bool * string * int, Refusal> = canonical s |> Result.map split

    /// `(negative, digits, scale)` of a decimal text, or `None` where it is not decimal text or is past
    /// the limit.
    let parts (s: string) : (bool * string * int) option =
        match read s with
        | Ok p -> Some p
        | Error _ -> None

    /// The canonical text of `±digits × 10^-scale`, whatever its length.
    let private write (negative: bool) (digits: string) (scale: int) : string =
        let digits = trimLeading digits

        let text =
            if scale <= 0 then
                if digits = "0" then
                    digits
                else
                    digits + System.String('0', -scale)
            else
                let padded = digits.PadLeft(scale + 1, '0')
                let whole = padded.Substring(0, padded.Length - scale)
                let fraction = padded.Substring(padded.Length - scale).TrimEnd '0'
                if fraction = "" then whole else whole + "." + fraction

        if negative && digits <> "0" then "-" + text else text

    /// `write`, as an answer.
    let private render (negative: bool) (digits: string) (scale: int) : Result<string, Refusal> =
        judged (write negative digits scale)

    let private digit (c: char) : int = int c - int '0'

    /// Compare two magnitudes (no leading zeros).
    let private compareMag (a: string) (b: string) : int =
        if a.Length <> b.Length then
            compare a.Length b.Length
        else
            sign (System.String.CompareOrdinal(a, b))

    let private addMag (a: string) (b: string) : string =
        let n = max a.Length b.Length
        let a = a.PadLeft(n, '0')
        let b = b.PadLeft(n, '0')
        let out = Array.zeroCreate<char> (n + 1)
        let mutable carry = 0

        for i in n - 1 .. -1 .. 0 do
            let d = digit a[i] + digit b[i] + carry
            out[i + 1] <- char (int '0' + d % 10)
            carry <- d / 10

        out[0] <- char (int '0' + carry)
        trimLeading (System.String out)

    /// `a - b` for magnitudes with `a >= b`.
    let private subMag (a: string) (b: string) : string =
        let b = b.PadLeft(a.Length, '0')
        let out = Array.zeroCreate<char> a.Length
        let mutable borrow = 0

        for i in a.Length - 1 .. -1 .. 0 do
            let d = digit a[i] - digit b[i] - borrow

            if d < 0 then
                out[i] <- char (int '0' + d + 10)
                borrow <- 1
            else
                out[i] <- char (int '0' + d)
                borrow <- 0

        trimLeading (System.String out)

    let private mulMag (a: string) (b: string) : string =
        if a = "0" || b = "0" then
            "0"
        else
            let acc = Array.zeroCreate<int> (a.Length + b.Length)

            for i in a.Length - 1 .. -1 .. 0 do
                for j in b.Length - 1 .. -1 .. 0 do
                    acc[i + j + 1] <- acc[i + j + 1] + digit a[i] * digit b[j]

            for k in acc.Length - 1 .. -1 .. 1 do
                acc[k - 1] <- acc[k - 1] + acc[k] / 10
                acc[k] <- acc[k] % 10

            trimLeading (System.String(acc |> Array.map (fun d -> char (int '0' + d))))

    /// Quotient and remainder of two magnitudes, `b` non-zero — long division, one digit at a time.
    let private divModMag (a: string) (b: string) : string * string =
        let q = System.Text.StringBuilder()
        let mutable r = "0"

        for c in a do
            r <- trimLeading (r + string c)
            let mutable d = 0

            while compareMag r b >= 0 do
                r <- subMag r b
                d <- d + 1

            q.Append(char (int '0' + d)) |> ignore

        trimLeading (q.ToString()), r

    let private shift (digits: string) (places: int) : string =
        if digits = "0" then
            digits
        else
            digits + System.String('0', places)

    /// Signed addition of `(negative, magnitude)` pairs.
    let private addSigned (na: bool, ma: string) (nb: bool, mb: string) : bool * string =
        if na = nb then
            na, addMag ma mb
        else
            match compareMag ma mb with
            | 0 -> false, "0"
            | c when c > 0 -> na, subMag ma mb
            | _ -> nb, subMag mb ma

    /// Both operands at their common scale.
    let private aligned (sa: int, da: string) (sb: int, db: string) : int * string * string =
        let scale = max sa sb
        scale, shift da (scale - sa), shift db (scale - sb)

    /// Both operands read, the left one's refusal first.
    let private both
        (f: bool * string * int -> bool * string * int -> Result<'T, Refusal>)
        (a: string)
        (b: string)
        : Result<'T, Refusal> =
        match read a, read b with
        | Ok x, Ok y -> f x y
        | Error e, _
        | _, Error e -> Error e

    /// The exact sum, whatever its length.
    let private sum (na: bool, da: string, sa: int) (nb: bool, db: string, sb: int) : string =
        let scale, ma, mb = aligned (sa, da) (sb, db)
        let n, m = addSigned (na, ma) (nb, mb)
        write n m scale

    let abs (a: string) : Result<string, Refusal> =
        read a |> Result.bind (fun (_, d, s) -> render false d s)

    let add (a: string) (b: string) : Result<string, Refusal> = both (fun x y -> judged (sum x y)) a b

    let sub (a: string) (b: string) : Result<string, Refusal> =
        both (fun x (n, d, s) -> judged (sum x (not n, d, s))) a b

    /// One step of a running total (Phase 827): `total`, `0` or what an earlier step answered, and an
    /// operand. The total is not held to the limit — whoever gives it out judges it (`judged`) — so the
    /// order of the rows never decides whether a sum is refused; only the operand is. The substrate's
    /// addition is the fast one, and is asked where it cannot refuse the total itself.
    let addToTotal (total: string) (b: string) : Result<string, Refusal> =
        canonical b
        |> Result.map (fun b ->
            let fast =
                if total.Length < maxDigits && b.Length < maxDigits then
                    DecimalText.add total b
                else
                    None

            match fast with
            | Some t -> t
            | None -> sum (split total) (split b))

    let mul (a: string) (b: string) : Result<string, Refusal> =
        both (fun (na, da, sa) (nb, db, sb) -> render (na <> nb) (mulMag da db) (sa + sb)) a b

    /// The product of two canonical INTEGER texts, exact whatever its length: the powers and the float
    /// digits the evaluator builds, none of them past a few hundred digits.
    let mulIntegers (a: string) (b: string) : string =
        let na, da, _ = split a
        let nb, db, _ = split b
        write (na <> nb) (mulMag da db) 0

    /// The remainder of a truncating division, with the dividend's sign — the integer `Mod`'s
    /// convention, and exact: both operands at one scale, the remainder is at that scale. `Ok None`
    /// for a zero divisor, which the evaluator answers `Null` as it does for an integer `Mod`. Under
    /// both operands in magnitude and at the finer scale, a remainder is no longer than one of them,
    /// so two operands inside the limit are never refused.
    let rem (a: string) (b: string) : Result<string option, Refusal> =
        both
            (fun (na, da, sa) (_, db, sb) ->
                if isZeroDigits db then
                    Ok None
                else
                    let scale, ma, mb = aligned (sa, da) (sb, db)
                    let _, r = divModMag ma mb
                    render na r scale |> Result.map Some)
            a
            b

    /// `numerator / denominator` (magnitudes, the denominator non-zero) rounded to an integer under
    /// `mode`, where `negative` is the sign of the exact quotient: the quotient's digits by long
    /// division, then the remainder decides the last one — twice the remainder against the divisor
    /// for the three half-way modes, its being non-zero for the four directed ones. One rounding,
    /// of the exact value: never a double rounding.
    let private roundQuotient (mode: RoundingMode) (negative: bool) (numerator: string) (denominator: string) : string =
        let q, r = divModMag numerator denominator

        if r = "0" then
            q
        else
            let half = compareMag (addMag r r) denominator
            let bump = addMag q "1"

            match mode with
            | RoundingMode.Down -> q
            | RoundingMode.Up -> bump
            | RoundingMode.Ceiling -> if negative then q else bump
            | RoundingMode.Floor -> if negative then bump else q
            | RoundingMode.HalfUp -> if half >= 0 then bump else q
            | RoundingMode.HalfDown -> if half > 0 then bump else q
            | RoundingMode.HalfEven ->
                if half > 0 then bump
                elif half < 0 then q
                elif digit q[q.Length - 1] % 2 = 0 then q
                else bump

    /// `decimal` brought to `scale` places under `mode` — exact (the value itself) where it already
    /// has no more places than that. The scale is one in `0 .. maxScale`: the evaluator refuses any
    /// other by name before it gets here. A rounding drops a digit for the one it may carry into, so an
    /// operand inside the limit is never refused.
    let quantize (mode: RoundingMode) (scale: int) (decimal: string) : Result<string, Refusal> =
        read decimal
        |> Result.bind (fun (n, d, s) ->
            if s <= scale then
                render n d s
            else
                render n (roundQuotient mode n d (shift "1" (s - scale))) scale)

    /// `dividend / divisor` correctly rounded to `scale` places under `mode`, a scale in
    /// `0 .. maxScale` as `quantize`'s is. `Ok None` for a zero divisor.
    let divide (mode: RoundingMode) (scale: int) (dividend: string) (divisor: string) : Result<string option, Refusal> =
        both
            (fun (na, da, sa) (nb, db, sb) ->
                if isZeroDigits db then
                    Ok None
                else
                    // dividend / divisor = (da / db) * 10^(sb - sa); scaled by 10^scale, the integer to
                    // round is da * 10^e / db with e = sb - sa + scale.
                    let e = sb - sa + scale
                    let numerator = if e >= 0 then shift da e else da
                    let denominator = if e >= 0 then db else shift db (-e)
                    let negative = (na <> nb) && not (isZeroDigits da)

                    render negative (roundQuotient mode negative numerator denominator) scale
                    |> Result.map Some)
            dividend
            divisor

    /// The decimal text of a FINITE float — its shortest round-trip digits (`FloatLayout.finite`,
    /// one layout on every host) laid out without an exponent. `None` for NaN and the infinities.
    /// This is the one place an approximation enters a decimal: the digits are the float's, and
    /// the float was already the nearest it could hold to whatever it was meant to be.
    let ofFloat (f: float) : string option =
        if System.Double.IsNaN f || System.Double.IsInfinity f then
            None
        else
            let text = FloatLayout.finite f
            let e = text.IndexOfAny [| 'E'; 'e' |]

            if e < 0 then
                DecimalText.tryCanonical text
            else
                let mantissa = text.Substring(0, e)
                let exponent = int (text.Substring(e + 1))

                parts mantissa
                |> Option.map (fun (n, d, s) ->
                    let scale = s - exponent

                    // At most 309 integer digits or 324 places, so never past the limit.
                    write n d scale)

    /// The integer part of a decimal (truncated toward zero) as an `int64`, or `None` past `int64`. The sign is
    /// read with the digits: the least `int64`'s magnitude is itself no `int64` (Phase 826, D826.1).
    let truncateToInt64 (a: string) : int64 option =
        parts a
        |> Option.bind (fun (n, d, s) ->
            let whole = if s >= d.Length then "0" else d.Substring(0, d.Length - s)
            Int64Text.tryParse (if n && whole <> "0" then "-" + whole else whole))

/// Phase 32 - upper and lower case from the fixed table (`CaseTable.fs`, D32.1): one character to one character,
/// whatever stands beside it. No host asks its platform, whose answer moves with its Unicode data.
module internal TextCase =

    /// What is added to each code point, by page: `pages[cp >>> 8][cp &&& 0xFF]`. A page with no letter is shared.
    let private pagesOf (runs: (int * int * int * int)[]) : int[][] =
        let unmoved: int[] = Array.zeroCreate 0x100
        let pages = Array.create 0x1100 unmoved

        for first, last, step, delta in runs do
            for cp in first..step..last do
                let page = cp >>> 8

                if System.Object.ReferenceEquals(pages[page], unmoved) then
                    pages[page] <- Array.zeroCreate 0x100

                pages[page][cp &&& 0xFF] <- delta

        pages

    let private upperPages = pagesOf CaseTable.upper
    let private lowerPages = pagesOf CaseTable.lower

#if FABLE_COMPILER
    /// A plain array, which a call takes as its arguments faster than a typed one.
    [<Fable.Core.Emit("new Array($0)")>]
    let private unitsOf (length: int) : int[] = Fable.Core.Util.jsNative

    let inline private unit (code: int) : int = code

    [<Fable.Core.Emit("String.fromCharCode.apply(null, $0)")>]
    let private piece (units: int[]) : string = Fable.Core.Util.jsNative

    let private textOf (units: int[]) : string =
        // In pieces, for a host bounds how many arguments a call takes.
        if units.Length <= 1024 then
            piece units
        else
            [ for from in 0..1024 .. units.Length - 1 -> piece (Array.sub units from (min 1024 (units.Length - from))) ]
            |> String.concat ""
#else
    let private unitsOf (length: int) : char[] = Array.zeroCreate length
    let inline private unit (code: int) : char = char code
    let private textOf (units: char[]) : string = System.String units
#endif

    /// `s` with each character moved by `pages`, or `s` itself where none moves. A surrogate pair is one
    /// character, and half of one is left alone. A letter and the one it maps to are as long as each other in
    /// UTF-16, so the answer is as long as `s`.
    let private byPages (pages: int[][]) (s: string) : string =
        let units = unitsOf s.Length
        let basic = pages[0]
        let mutable moved = false
        let mutable at = 0

        while at < s.Length do
            let code = Raw.unitAt s at

            if code < 0x100 then
                let delta = Raw.get code basic

                if delta <> 0 then
                    moved <- true

                Raw.set units at (unit (code + delta))
                at <- at + 1
            else
                let low =
                    if code >= 0xD800 && code <= 0xDBFF && at + 1 < s.Length then
                        Raw.unitAt s (at + 1)
                    else
                        0

                if low >= 0xDC00 && low <= 0xDFFF then
                    let cp = 0x10000 + ((code - 0xD800) <<< 10) + (low - 0xDC00)
                    let delta = Raw.get (cp &&& 0xFF) (Raw.get (cp >>> 8) pages)

                    if delta <> 0 then
                        moved <- true

                    let answer = cp + delta - 0x10000
                    Raw.set units at (unit (0xD800 + (answer >>> 10)))
                    Raw.set units (at + 1) (unit (0xDC00 + (answer &&& 0x3FF)))
                    at <- at + 2
                else
                    let delta = Raw.get (code &&& 0xFF) (Raw.get (code >>> 8) pages)

                    if delta <> 0 then
                        moved <- true

                    Raw.set units at (unit (code + delta))
                    at <- at + 1

        if moved then textOf units else s

#if FABLE_COMPILER
    // Over ASCII the reader above is already the quickest this host has: it looks each unit up in one array.
    let upper (s: string) : string = byPages upperPages s
    let lower (s: string) : string = byPages lowerPages s
#else
    /// Fills a text with an ASCII one, its 26 letters from `first` moved by `delta`, a block at a time.
    let private asciiFill =
        System.Buffers.SpanAction<char, struct (string * uint16 * uint16)>(fun out (struct (s, first, delta)) ->
            let source =
                System.Runtime.InteropServices.MemoryMarshal.Cast<char, uint16>(System.MemoryExtensions.AsSpan s)

            let target = System.Runtime.InteropServices.MemoryMarshal.Cast<char, uint16> out
            let width = System.Numerics.Vector<uint16>.Count
            let mutable at = 0

            if source.Length >= width then
                let firsts = System.Numerics.Vector<uint16> first
                let deltas = System.Numerics.Vector<uint16> delta
                let count = System.Numerics.Vector<uint16> 26us

                while at + width <= source.Length do
                    let units = System.Numerics.Vector<uint16>(source.Slice(at, width))
                    let isLetter = System.Numerics.Vector.LessThan(units - firsts, count)
                    (units + (isLetter &&& deltas)).CopyTo(target.Slice(at, width))
                    at <- at + width

            while at < source.Length do
                let unit = source[at]
                target[at] <- if unit - first < 26us then unit + delta else unit
                at <- at + 1)

    let private mapped (first: char) (delta: int) (pages: int[][]) (s: string) : string =
        let span = System.MemoryExtensions.AsSpan s

        if not (System.Text.Ascii.IsValid span) then
            byPages pages s
        elif System.MemoryExtensions.IndexOfAnyInRange(span, first, char (int first + 25)) < 0 then
            s
        else
            System.String.Create(s.Length, struct (s, uint16 first, uint16 delta), asciiFill)

    let upper (s: string) : string = mapped 'a' -0x20 upperPages s
    let lower (s: string) : string = mapped 'A' 0x20 lowerPages s
#endif
