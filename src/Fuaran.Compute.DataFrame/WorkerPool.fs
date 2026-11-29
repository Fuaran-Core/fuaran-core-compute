namespace Fuaran.Compute

open Fuaran.Core
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec
// This namespace again, last: the files before this one declare names the opens above also carry (an
// `EvalError` case is a `QueryError` one where a host compiles the substrate's sources beside these), and a
// declaration took precedence over an open while the two shared one file (Phase 736, `D736.1`).
open Fuaran.Compute

// The step as data and the worker pool that runs it (Phases 375 and 376). Moved out of `DataFrame.fs` unchanged
// by Phase 736 (`D736.1`); after `DataFrame.fs` in the compile order, because a hand-off compiles and runs its step
// through the evaluator's own `DataFrame.resolveExpr` and row loops, and the pool is the runner of `DataFrame.pool`.

// ============================================================================
//  Phase 375 — the step as data: a row-local step handed to a runner that
//  shares no closure with the caller.
//
//  The morsel runner Layer 6 runs (`KernelSet.RunMorsels`) takes a closure over
//  the frame, the compiled tree and the caller's result arrays, which cannot
//  cross into a Web Worker (compute `DECISIONS.md` D10 item 4b). The hand-off
//  below is that step as PLAIN DATA: the step and its environment on the
//  canonical wire, the frame's schema, the vectors the step reads (int and float
//  values as they are, bool values and validity masks as bytes), the logical
//  rows, the morsel geometry and range, and the result slots — strings, numbers
//  and arrays of numbers only, so it survives a structured clone, and every
//  array in it is one a typed array over shared memory can back.
//
//  There is ONE compile path. A runner rebuilds the frame from the data, resolves
//  and compiles the step with the evaluator's own `resolveExpr` / `compileExpr`,
//  and runs each morsel through the evaluator's own row loop (`filterMorsel`,
//  `deriveMorsel`) — the loops the sequential member runs. The caller finishes:
//  a `Filter`'s kept rows concatenated in morsel order (`keptInOrder`), a
//  `Derive`'s carrier through `derivedTyped`; an error is recovered by re-running
//  the first failed morsel on the caller's thread, through the same loop, so the
//  error crosses no boundary and is the one the sequential member raises.
//
//  A step is handed off only when the wire carries it exactly (it decodes back to
//  itself, and so does its environment), when every column it reads is an int,
//  float or bool vector (a string, decimal or boxed column cannot be shared), when
//  it is not a comparison-kernel filter (Phase 270's bitmap answers that one), and
//  when a `Derive`'s root is typed int, float or bool. Every other step runs as it
//  always ran. Internal: the worker pool (`WorkerPool`, below; Phase 376) is its
//  runner, and the laws (`MorselHandOffTests`, `PooledLawTests`) hold every handed-off
//  step byte-identical to the sequential member.
// ============================================================================

/// One row-local step as plain data (Phase 375): what a runner needs to compile and run a range of
/// the step's morsels without any closure of the caller's, and the slots it writes its results to.
type internal MorselHandOff =
    {
        /// The step — a `Filter` or a `Derive` — as a one-step pipeline on the canonical wire.
        Step: string
        /// The evaluation environment on the canonical wire: an object from each bound name to the
        /// `lit` expression of its cell.
        Env: string
        /// The frame's schema, every column, as the canonical wire of its field documents
        /// (`ColumnCodec.fieldJson`: name, type and the metadata a field states — Phase 429, so a
        /// hand-off's answer carries what the sequential path's does). A STRING, as `Step` and `Env`
        /// are: a hand-off crosses a worker boundary by structured clone, which carries primitives
        /// and arrays and not a map's comparer.
        Fields: string
        /// What is carried of each column: `0` nothing (the step reads no such column), `1` int
        /// values (`Ints`), `2` float values (`Floats`), `3` bool values as bytes (`Bools`); a
        /// carried column's validity mask is in `Masks`, one byte a row. Empty where not carried.
        Kinds: int[]
        Ints: int[][]
        Floats: float[][]
        Bools: Mask[]
        Masks: Mask[]
        /// The frame's physical row count: the length of every carried vector.
        Count: int
        /// The physical row of every logical row, in logical order.
        Rows: int[]
        /// The rows in one morsel: morsel `j` is the logical rows from `j * MorselRows` to the next.
        MorselRows: int
        /// The morsels a runner given this record runs: `First .. Last - 1`.
        First: int
        Last: int
        /// What the step answers: `0` a `Filter`'s kept rows; a `Derive`'s typed root, `1` int,
        /// `2` float, `3` bool.
        Root: int
        /// A `Filter`'s kept physical rows, morsel `j`'s from offset `j * MorselRows`, and how many
        /// each morsel kept.
        OutRows: int[]
        OutCounts: int[]
        /// `1` for a morsel that met an error.
        OutFailed: byte[]
        /// A `Derive`'s carrier at each physical row (the one its root's type names) and its mask.
        OutInts: int[]
        OutFloats: float[]
        OutBools: Mask
        OutMask: Mask
    }

module internal MorselHandOff =

    // Since Phase 376 the hand-off carries the frame's own arrays: a mask and a `Bools` vector's
    // values are a `Mask` (bytes under Fable), so nothing is copied between the evaluator's form and
    // the hand-off's; Phase 375 copied every mask to bytes to plan and back to `bool[]` in every
    // runner. Where allocation is shared (`Shared`: a host opted in to the pool) an array not yet over
    // shared memory is copied into it once, at plan; elsewhere every array is carried as it is.

    let private encodeEnv (env: Map<string, Cell>) : string =
        Canonical.write
            Rendering.CrossHost
            (JObj [ for KeyValue(name, c) in env -> name, DataFrameCodec.encodeExpr (Lit c) ])

    let private decodeEnv (s: string) : Map<string, Cell> option =
        match WireText.read s with
        | Ok(JObj fields) ->
            let cells =
                fields
                |> List.map (fun (name, el) ->
                    match DataFrameCodec.decodeExpr el with
                    | Ok(Lit c) -> Some(name, c)
                    | _ -> None)

            if List.forall Option.isSome cells then
                Some(cells |> List.choose id |> Map.ofList)
            else
                None
        | _ -> None

    let private decodeStep (s: string) : Transform option =
        match DataFrameCodec.decodePipeline s with
        | Ok [ t ] -> Some t
        | _ -> None

    /// The schema as its field documents, canonically rendered (Phase 429).
    let private encodeFields (cols: Schema) : string =
        Canonical.write Rendering.CrossHost (JArr(cols |> List.map ColumnCodec.fieldJson))

    let private decodeFields (s: string) : Schema option =
        match WireText.read s with
        | Ok(JArr items) ->
            let fields =
                items
                |> List.map (fun el ->
                    match ColumnCodec.decodeField el with
                    | Ok f -> Some f
                    | Error _ -> None)

            if List.forall Option.isSome fields then
                Some(fields |> List.choose id)
            else
                None
        | _ -> None

    /// The columns a resolved expression reads.
    let rec private reads (e: DataFrame.ResolvedExpr) : int list =
        match e with
        | DataFrame.RCol i -> [ i ]
        | DataFrame.RConst _
        | DataFrame.RFail _ -> []
        | DataFrame.RBinary(_, a, b) -> reads a @ reads b
        | DataFrame.RNot a
        | DataFrame.RCast(_, a)
        | DataFrame.RIsNull a
        | DataFrame.RRounded(_, _, a) -> reads a
        | DataFrame.RInterpolate(_, a) -> reads a
        | DataFrame.RCoalesce xs
        | DataFrame.RApplyFn(_, xs) -> List.collect reads xs
        | DataFrame.RCase(cases, e) -> (cases |> List.collect (fun (w, t) -> reads w @ reads t)) @ reads e
        | DataFrame.RInList(s, xs) -> reads s @ List.collect reads xs
        | DataFrame.RQuotient(_, _, a, b) -> reads a @ reads b

    /// A kernel set that computes nothing: `filterBits` through it answers only WHETHER the
    /// comparison kernels take a predicate, at no cost.
    let private dry: KernelSet =
        { Kernels.portable with
            CmpInts = fun _ _ _ _ _ -> [||]
            CmpFloats = fun _ _ _ _ _ -> [||]
            And = fun _ _ -> [||]
            Or = fun _ _ -> [||] }

    let private morsels (morselRows: int) (n: int) : int = (n + morselRows - 1) / morselRows

    /// How many morsels the hand-off's rows make.
    let morselCount (h: MorselHandOff) : int = morsels h.MorselRows h.Rows.Length

    /// The step `t` over `f` under `env` as data, in morsels of `morselRows` rows, the range covering
    /// every morsel — or `None` when the step is not one a runner may take (see the header), in
    /// which case it runs as it always ran.
    let planAt (morselRows: int) (env: Map<string, Cell>) (f: Frame) (t: Transform) : MorselHandOff option =
        let expr =
            match t with
            | Filter e
            | Derive(_, e) -> Some e
            | _ -> None

        match expr with
        | None -> None
        | Some _ when morselRows < 1 -> None
        // A step the unit check refuses (Phase 429) is the sequential path's to refuse, by name.
        | Some e when Result.isError (DataFrame.resolveUnits "" f.Cols e) -> None
        | Some e ->
            let step = DataFrameCodec.encodePipeline [ t ]
            let envWire = encodeEnv env
            let exact = decodeStep step = Some t && decodeEnv envWire = Some env
            let resolved = DataFrame.resolveExpr env f.Cols e
            let used = reads resolved |> List.distinct

            let shareable =
                used
                |> List.forall (fun i ->
                    match f.Vecs[i] with
                    | Ints _
                    | Floats _
                    | Bools _ -> true
                    | Strs _
                    | Decs _
                    | Dates _
                    | Stamps _
                    | Cells _ -> false)

            let root =
                match t with
                | Filter _ ->
                    let past =
                        match f.Sel with
                        | Some sel -> sel |> Array.exists (fun p -> p < 0 || p >= f.Count)
                        | None -> false

                    if past || Option.isSome (DataFrame.filterBits dry f resolved) then
                        None
                    else
                        Some 0
                | _ ->
                    match DataFrame.derivedTypingIn env f.Cols e with
                    | DataFrame.Refused -> None
                    | _ ->
                        match (DataFrame.compileExpr f resolved).Node with
                        | DataFrame.NInt _ -> Some 1
                        | DataFrame.NFloat _ -> Some 2
                        | DataFrame.NBool _ -> Some 3
                        | _ -> None

            match root with
            | Some root when exact && shareable ->
                let k = List.length f.Cols
                let rows = Shared.shareInts (Frame.physical f)
                let m = morsels morselRows rows.Length
                let kinds: int[] = Array.zeroCreate k
                let ints: int[][] = Array.create k [||]
                let floats: float[][] = Array.create k [||]
                let bools: Mask[] = Array.create k [||]
                let masks: Mask[] = Array.create k [||]

                for i in used do
                    match f.Vecs[i] with
                    | Ints(v, mask) ->
                        kinds[i] <- 1
                        ints[i] <- Shared.shareInts v
                        masks[i] <- Shared.shareMask mask
                    | Floats(v, mask) ->
                        kinds[i] <- 2
                        floats[i] <- Shared.shareFloats v
                        masks[i] <- Shared.shareMask mask
                    | Bools(v, mask) ->
                        kinds[i] <- 3
                        bools[i] <- Shared.shareMask v
                        masks[i] <- Shared.shareMask mask
                    | Strs _
                    | Decs _
                    | Dates _
                    | Stamps _
                    | Cells _ -> ()

                let sized (want: int) (n: int) = if root = want then n else 0

                // A derive's carrier and its mask in one buffer, as the sequential member allocates them.
                let struct (outInts, outFloats, outBools, outMask) =
                    match root with
                    | 1 ->
                        let struct (v, m) = Shared.intsAndMask f.Count
                        struct (v, Shared.floats 0, Shared.mask 0, m)
                    | 2 ->
                        let struct (v, m) = Shared.floatsAndMask f.Count
                        struct (Shared.ints 0, v, Shared.mask 0, m)
                    | 3 ->
                        let struct (v, m) = Shared.boolsAndMask f.Count
                        struct (Shared.ints 0, Shared.floats 0, v, m)
                    | _ -> struct (Shared.ints 0, Shared.floats 0, Shared.mask 0, Shared.mask 0)

                Some
                    { Step = step
                      Env = envWire
                      Fields = encodeFields f.Cols
                      Kinds = kinds
                      Ints = ints
                      Floats = floats
                      Bools = bools
                      Masks = masks
                      Count = f.Count
                      Rows = rows
                      MorselRows = morselRows
                      First = 0
                      Last = m
                      Root = root
                      OutRows = Shared.ints (sized 0 rows.Length)
                      OutCounts = Shared.ints m
                      OutFailed = Shared.bytes m
                      OutInts = outInts
                      OutFloats = outFloats
                      OutBools = outBools
                      OutMask = outMask }
            | _ -> None

    /// `planAt` in the evaluator's own morsels (`Kernels.MorselRows`).
    let plan (env: Map<string, Cell>) (f: Frame) (t: Transform) : MorselHandOff option =
        planAt Kernels.MorselRows env f t

    /// The frame, environment and step a runner rebuilds from the data alone. A column the step does
    /// not read is an empty placeholder: the compiled tree reads only the columns the step names.
    let rebuild (h: MorselHandOff) : Frame * Map<string, Cell> * Transform =
        let cols =
            match decodeFields h.Fields with
            | Some cols -> cols
            | None -> invalidOp "a hand-off whose schema does not decode"

        let vecs =
            Array.init (List.length cols) (fun i ->
                match h.Kinds[i] with
                | 1 -> Ints(h.Ints[i], h.Masks[i])
                | 2 -> Floats(h.Floats[i], h.Masks[i])
                | 3 -> Bools(h.Bools[i], h.Masks[i])
                | _ -> Cells [||])

        let frame: Frame =
            { Cols = cols
              Vecs = vecs
              Sel = Some h.Rows
              Count = h.Count }

        match decodeStep h.Step, decodeEnv h.Env with
        | Some t, Some env -> frame, env, t
        | _ -> invalidOp "a hand-off whose step or environment does not decode"

    /// The step resolved against the frame a runner rebuilt — once per range, before its morsels.
    let resolve (f: Frame) (env: Map<string, Cell>) (t: Transform) : DataFrame.ResolvedExpr =
        match t with
        | Filter e
        | Derive(_, e) -> DataFrame.resolveExpr env f.Cols e
        | _ -> invalidOp "a hand-off whose step is not row-local"

    /// Run morsel `j` over the logical rows `lo .. hi - 1` of the rebuilt step, writing its results
    /// to the hand-off's slots, through the evaluator's own row loop: what `run` does for each
    /// morsel of its range. A runner passes morsel `j`'s own rows; the laws pass others.
    let runSpan (f: Frame) (resolved: DataFrame.ResolvedExpr) (h: MorselHandOff) (j: int) (lo: int) (hi: int) : unit =
        let phys = h.Rows

        let failed =
            match h.Root with
            | 0 ->
                let struct (count, error) = DataFrame.filterMorsel f resolved phys h.OutRows lo hi

                h.OutCounts[j] <- count
                Option.isSome error
            | 1 ->
                let c = DataFrame.compileExpr f resolved

                DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickInt c) phys lo hi (fun p v ->
                    Raw.put h.OutInts p v
                    Mask.put h.OutMask p true)
                |> Option.isSome
            | 2 ->
                let c = DataFrame.compileExpr f resolved

                // The canonical NaN, as the sequential member puts it (Phase 404).
                DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickFloat c) phys lo hi (fun p v ->
                    Raw.put h.OutFloats p (DataFrame.canonicalNaN v)
                    Mask.put h.OutMask p true)
                |> Option.isSome
            | _ ->
                let c = DataFrame.compileExpr f resolved

                DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickBool c) phys lo hi (fun p v ->
                    Mask.put h.OutBools p v
                    Mask.put h.OutMask p true)
                |> Option.isSome

        h.OutFailed[j] <- if failed then 1uy else 0uy

    /// The runner's side: rebuild the step from the data, compile it, and run the morsels
    /// `First .. Last - 1` in order, each over its own rows, stopping at the first that fails.
    let run (h: MorselHandOff) : unit =
        let f, env, t = rebuild h
        let resolved = resolve f env t
        let n = h.Rows.Length
        let mutable j = h.First

        while j < h.Last do
            runSpan f resolved h j (j * h.MorselRows) (min n ((j + 1) * h.MorselRows))
            j <- if h.OutFailed[j] <> 0uy then h.Last else j + 1

    /// The caller's side, once every morsel has run: the step's answer from the result slots — the
    /// sequential member's answer, byte for byte. An error is recovered by re-running the first
    /// failed morsel on the caller's own frame through the same row loop.
    let finish (env: Map<string, Cell>) (f: Frame) (t: Transform) (h: MorselHandOff) : Result<Frame, EvalError> =
        let n = h.Rows.Length
        let m = morselCount h

        match Seq.tryFind (fun j -> h.OutFailed[j] <> 0uy) (seq { 0 .. m - 1 }) with
        | Some j ->
            let resolved = resolve f env t
            let lo = j * h.MorselRows
            let hi = min n ((j + 1) * h.MorselRows)

            let error =
                match h.Root with
                | 0 ->
                    let struct (_, error) =
                        DataFrame.filterMorsel f resolved h.Rows (Array.zeroCreate n) lo hi

                    error
                | 1 ->
                    let c = DataFrame.compileExpr f resolved
                    DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickInt c) h.Rows lo hi (fun _ _ -> ())
                | 2 ->
                    let c = DataFrame.compileExpr f resolved
                    DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickFloat c) h.Rows lo hi (fun _ _ -> ())
                | _ ->
                    let c = DataFrame.compileExpr f resolved
                    DataFrame.deriveMorsel c.Slot (DataFrame.rootOf DataFrame.pickBool c) h.Rows lo hi (fun _ _ -> ())

            match error with
            | Some e -> Error e
            | None -> invalidOp "a morsel the runner failed answers no error on the caller's thread"
        | None ->
            match t with
            | Filter _ -> Ok(Frame.select f (DataFrame.keptInOrder h.MorselRows h.OutRows h.OutCounts))
            | Derive(name, e) ->
                let dt = DataFrame.derivedTypingIn env f.Cols e

                let unit =
                    match DataFrame.resolveUnits "" f.Cols e with
                    | Ok(u, _) -> u
                    | Error _ -> None

                let mask = h.OutMask

                let ty, vec =
                    match h.Root with
                    | 1 -> DataFrame.derivedTyped dt f.Count h.Rows IntType (Ints(h.OutInts, mask)) mask
                    | 2 -> DataFrame.derivedTyped dt f.Count h.Rows FloatType (Floats(h.OutFloats, mask)) mask
                    | _ -> DataFrame.derivedTyped dt f.Count h.Rows BoolType (Bools(h.OutBools, mask)) mask

                Ok(Frame.withColumn f name ty vec |> DataFrame.unitised name unit)
            | _ -> invalidOp "a hand-off whose step is not row-local"

    /// The step through a runner: planned, handed to `runner` (which must run every morsel of the
    /// hand-off it is given, in any order and on any thread), and finished — or `None` when the step
    /// is not handed off.
    let evalWith
        (runner: MorselHandOff -> unit)
        (morselRows: int)
        (env: Map<string, Cell>)
        (f: Frame)
        (t: Transform)
        : Result<Frame, EvalError> option =
        planAt morselRows env f t
        |> Option.map (fun h ->
            runner h
            finish env f t h)

// ============================================================================
//  The worker pool (Phase 376) — D10's yes, built on the step as data.
//
//  A host opts in (`WorkerPool.optIn`) by handing the pool a way to start a
//  worker; each worker runs a script the host owns that imports this package
//  and calls `WorkerPool.serve`. Only on a realm with shared memory: without
//  `SharedArrayBuffer` (a page served without COOP/COEP) the opt-in answers
//  `false` and nothing changes. Once opted in, the frame allocates its int and
//  float values and its masks over shared memory (`Shared`), so a hand-off
//  (`MorselHandOff`) reaches a worker by reference, and `evalToPreparedAsync`
//  — the only route here — hands each eligible `Filter` and `Derive` of at
//  least `PoolRows` rows to the pool.
//
//  One job at a time. The caller posts the hand-off to every worker that has
//  reported ready, then drains morsels beside them; every runner claims the
//  next morsel from one shared counter, so each morsel lands in its own result
//  slots, and the caller finishes in morsel order (`MorselHandOff.finish`):
//  the kept rows concatenated morsel by morsel, a derived column assembled by
//  physical row. A morsel that fails is flagged, no runner claims past it,
//  and the caller re-runs the first failed morsel to answer its error (375's
//  rule). A worker that faults, or whose error event the host forwards, is
//  retired and the step is answered by the sequential member: the pool never
//  answers differently, it answers or it steps aside.
//
//  The pool starts lazily: the first eligible step starts the workers and
//  runs as it always ran while they load; each worker is used from the step
//  after it reports ready, and stays warm until `optOut`.
// ============================================================================

/// A worker the host started for the pool (Phase 376), as the pool talks to it. A host wraps what
/// its platform gives it: a Web Worker's `postMessage`, `onmessage` (passing `event.data`) and
/// `terminate`, or node's `worker_threads` equivalents. The worker must run a script that calls
/// `WorkerPool.serve`; its error event, where the platform has one, is forwarded to the listener as
/// `null`, and the pool then retires the worker.
type MorselWorker =
    /// Send `message` to the worker.
    abstract Post: message: obj -> unit
    /// Hand every message the worker sends to `handler`.
    abstract Listen: handler: (obj -> unit) -> unit
    /// Stop the worker.
    abstract Stop: unit -> unit

/// One job, as the caller posts it to each worker: the hand-off and the shared control words
/// (`0` the next morsel to claim, `1` set once a morsel has failed, `2` how many runners have
/// finished, `3` how many morsels the workers ran).
type internal MorselJob =
    { Job: int
      HandOff: MorselHandOff
      Control: int[] }

/// What a worker sends back: `Ready` once on start, then one reply per job, `Faulted` when the
/// worker failed to run its share (`Fault` says why).
type internal MorselReply =
    { Ready: bool
      Job: int
      Faulted: bool
      Fault: string }

/// The atomic operations the runners share their control words through: `Atomics` over shared
/// memory under Fable, `Interlocked` / `Volatile` on .NET.
module internal Atomic =

#if FABLE_COMPILER
    /// Add `v` to `a[i]`, answering what it held before.
    [<Fable.Core.Emit("Atomics.add($0, $1, $2)")>]
    let fetchAdd (a: int[]) (i: int) (v: int) : int = Fable.Core.Util.jsNative

    /// `a[i]`, read atomically.
    [<Fable.Core.Emit("Atomics.load($0, $1)")>]
    let load (a: int[]) (i: int) : int = Fable.Core.Util.jsNative

    /// `a[i] <- v`, written atomically.
    [<Fable.Core.Emit("Atomics.store($0, $1, $2)")>]
    let store (a: int[]) (i: int) (v: int) : unit = Fable.Core.Util.jsNative
#else
    /// Add `v` to `a[i]`, answering what it held before.
    let fetchAdd (a: int[]) (i: int) (v: int) : int =
        System.Threading.Interlocked.Add(&a[i], v) - v

    /// `a[i]`, read atomically.
    let load (a: int[]) (i: int) : int = System.Threading.Volatile.Read(&a[i])

    /// `a[i] <- v`, written atomically.
    let store (a: int[]) (i: int) (v: int) : unit =
        System.Threading.Volatile.Write(&a[i], v)
#endif

/// The worker pool (Phase 376): opt-in, and reached only through `DataFrame.evalToPreparedAsync`.
[<RequireQualifiedAccess>]
module WorkerPool =

    /// The logical rows from which a step goes to the pool (four morsels); a smaller frame runs on the
    /// caller's thread as it always did. Set from this phase's own measurement
    /// (`benchmarks/results/2026-10-06-i7-9700-phase-376.md`), the evaluator's `filter` and `derive`
    /// under node and in Edge from the page's thread and from a dedicated worker, at 2, 4 and 8
    /// threads: at 10,000 rows (two morsels) it was faster in 7 of 18 cells, by at most 14 per cent,
    /// and more than doubled the time at eight threads on the page's thread; at 20,000 rows it was
    /// faster in 15 of 18; at 50,000 in all 18.
    [<Literal>]
    let PoolRows = 32768

    /// How a runner runs morsel `j` over the logical rows `lo .. hi - 1` of a rebuilt step: the
    /// pool runs `MorselHandOff.runSpan`; the laws hand it perturbed ones.
    type internal Span = Frame -> DataFrame.ResolvedExpr -> MorselHandOff -> int -> int -> int -> unit

    /// Run morsels of `h`, claimed one at a time from the shared counter, until none is left or
    /// one has failed: what every runner does, the caller included. Answers how many it ran.
    let internal drain (span: Span) (h: MorselHandOff) (control: int[]) : int =
        let f, env, t = MorselHandOff.rebuild h
        let resolved = MorselHandOff.resolve f env t
        let n = h.Rows.Length
        let mutable ran = 0
        let mutable going = true

        while going do
            if Atomic.load control 1 <> 0 then
                going <- false
            else
                let j = Atomic.fetchAdd control 0 1

                if j >= h.Last then
                    going <- false
                else
                    span f resolved h j (j * h.MorselRows) (min n ((j + 1) * h.MorselRows))
                    ran <- ran + 1

                    if h.OutFailed[j] <> 0uy then
                        Atomic.store control 1 1

        ran

    /// The worker's side with the morsel runner `span`: `serve`, for the laws' perturbed runners.
    let internal serveWith (span: Span) (post: obj -> unit) : obj -> unit =
        post (
            box
                { Ready = true
                  Job = -1
                  Faulted = false
                  Fault = "" }
        )

        fun (message: obj) ->
            let job = unbox<MorselJob> message

            let reply =
                try
                    let ran = drain span job.HandOff job.Control
                    Atomic.fetchAdd job.Control 3 ran |> ignore

                    { Ready = false
                      Job = job.Job
                      Faulted = false
                      Fault = "" }
                with e ->
                    { Ready = false
                      Job = job.Job
                      Faulted = true
                      Fault = e.Message }

            // The runner's last act on the shared words, so the caller's atomic read of them after
            // every reply sees every slot this runner wrote.
            Atomic.fetchAdd job.Control 2 1 |> ignore
            post (box reply)

    /// The worker's side (Phase 376). A worker's script calls this once with the function that posts
    /// a message back (`m => self.postMessage(m)` in a Web Worker, `m => parentPort.postMessage(m)`
    /// under node), and hands every message it receives to the function this answers
    /// (`self.onmessage = e => handle(e.data)`). The worker reports ready at once, then runs its share
    /// of each job and replies.
    let serve (post: obj -> unit) : obj -> unit = serveWith MorselHandOff.runSpan post

    let mutable private workerMorsels = 0

    /// The morsels the pool's workers (not the caller) have run since this realm loaded: the laws read
    /// it to show that the workers, and not the caller alone, answered. A function, not the mutable
    /// itself, because Fable reads a `let` bound to a mutable module value as an alias of it.
    let internal morselsByWorkers () : int = workerMorsels

    /// One opted-in pool: its workers, which of them are ready or retired, and the job in flight.
    [<AllowNullLiteral>]
    type private Pool
        (start: unit -> MorselWorker, size: int, minRows: int, morselRows: int, span: Span, callerDrains: bool) =
        let workers: MorselWorker[] = Array.zeroCreate size
        let ready: bool[] = Array.zeroCreate size
        let retired: bool[] = Array.zeroCreate size
        let busy: int[] = Array.zeroCreate 1
        let mutable started = false
        let mutable nextJob = 0
        // The job awaiting replies (`-1` for none), what a reply to it does, and who waits for the
        // workers to settle.
        let mutable awaiting = -1
        let mutable onReply: int -> MorselReply -> unit = fun _ _ -> ()
        let mutable onSettled: unit -> unit = fun () -> ()

        member _.MinRows = minRows
        member _.MorselRows = morselRows
        member _.Span = span

        /// A message from worker `w`.
        member _.Hear (w: int) (message: obj) : unit =
            if isNull message then
                retired[w] <- true

                if awaiting >= 0 then
                    onReply
                        w
                        { Ready = false
                          Job = awaiting
                          Faulted = true
                          Fault = "the worker failed" }
                else
                    onSettled ()
            else
                let reply = unbox<MorselReply> message

                if reply.Ready then
                    ready[w] <- true
                    onSettled ()
                elif reply.Job = awaiting then
                    onReply w reply

        /// Start the workers, once.
        member this.Start() : unit =
            if not started then
                started <- true

                for w in 0 .. size - 1 do
                    let worker = start ()
                    workers[w] <- worker
                    worker.Listen(this.Hear w)

        /// The workers that have reported ready and not been retired.
        member _.Live() : int list =
            [ for w in 0 .. size - 1 do
                  if ready[w] && not retired[w] then
                      yield w ]

        /// Has every worker reported ready, or been retired?
        member _.Settled() : bool =
            started && Array.forall2 (fun r d -> r || d) ready retired

        /// Call `k` whenever a worker reports ready or is retired.
        member _.WhenSettled(k: unit -> unit) : unit = onSettled <- k

        member _.TryAcquire() : bool = Atomic.fetchAdd busy 0 1 = 0
        member _.Release() : unit = Atomic.store busy 0 0

        member _.Stop() : unit =
            for w in 0 .. size - 1 do
                if not (isNull (box workers[w])) then
                    workers[w].Stop()

        /// Run every morsel of `h` across the workers `targets` and the caller; answers whether every
        /// runner finished its share (no worker faulted).
        member this.Run(h: MorselHandOff, targets: int list) : Async<bool> =
            Async.FromContinuations(fun (ok, _, _) ->
                let control = Shared.ints 4
                control[0] <- h.First
                // Every target and the caller; the last of them to finish settles the job. A worker
                // counts once: its reply, or its failure, whichever comes first.
                let remaining = [| List.length targets + 1 |]
                let pending: int[] = Array.zeroCreate size
                let faulted = [| 0 |]

                for w in targets do
                    pending[w] <- 1

                let settle () =
                    if Atomic.fetchAdd remaining 0 -1 = 1 then
                        awaiting <- -1
                        // The atomic read that orders every runner's writes before the caller's.
                        Atomic.load control 2 |> ignore
                        workerMorsels <- workerMorsels + Atomic.load control 3
                        ok (Atomic.load faulted 0 = 0)

                nextJob <- nextJob + 1
                let job = nextJob
                awaiting <- job

                onReply <-
                    fun w reply ->
                        if Atomic.fetchAdd pending w -1 = 1 then
                            if reply.Faulted then
                                retired[w] <- true
                                Atomic.store faulted 0 1
                                // A faulted runner may hold morsels it claimed and never ran: no
                                // runner claims another, and the step goes to the sequential member.
                                Atomic.store control 1 1

                            settle ()

                let message =
                    box
                        { Job = job
                          HandOff = h
                          Control = control }

                for w in targets do
                    workers[w].Post message

                if callerDrains then
                    drain this.Span h control |> ignore

                Atomic.fetchAdd control 2 1 |> ignore
                settle ())

    let mutable private current: Pool = null

    /// The pool's step: `Some` work for a row-local step it takes, `None` for one it leaves to the
    /// caller's thread.
    let private step (pool: Pool) (env: Map<string, Cell>) (f: Frame) (t: Transform) =
        if Frame.rows f < pool.MinRows then
            None
        else
            pool.Start()

            match pool.Live() with
            | [] -> None
            | targets ->
                match MorselHandOff.planAt pool.MorselRows env f t with
                | None -> None
                | Some h ->
                    Some(
                        async {
                            let! complete =
                                if pool.TryAcquire() then
                                    async {
                                        try
                                            return! pool.Run(h, targets)
                                        finally
                                            pool.Release()
                                    }
                                else
                                    // Another evaluation holds the pool: this one runs its morsels
                                    // on its own thread, through the same loop.
                                    async {
                                        let control = Shared.ints 4
                                        control[0] <- h.First
                                        drain pool.Span h control |> ignore
                                        return true
                                    }

                            if complete then
                                return MorselHandOff.finish env f t h
                            else
                                return DataFrame.evalStepWith Kernels.host DataFrame.noResolve env f t
                        }
                    )

    /// Stop the pool's workers and allocate as before; `evalToPreparedAsync` then runs every step on
    /// the caller's thread. Nothing, when the host has not opted in.
    let optOut () : unit =
        if not (isNull current) then
            current.Stop()
            current <- null
            DataFrame.pool <- None
            Shared.disable ()

    /// `optIn` with the pool's floor in rows, its morsel size, its morsel runner, and whether the caller
    /// drains morsels beside the workers: the laws run the pool over small frames and small morsels,
    /// with perturbed runners, and with the workers alone.
    let internal optInWith
        (start: unit -> MorselWorker)
        (workers: int)
        (minRows: int)
        (morselRows: int)
        (span: Span)
        (callerDrains: bool)
        : bool =
        if workers < 1 then
            invalidArg "workers" "a pool needs at least one worker"

        optOut ()

        if not (Shared.enable ()) then
            false
        else
            let pool = Pool(start, workers, minRows, morselRows, span, callerDrains)
            current <- pool

            DataFrame.pool <-
                Some
                    { new DataFrame.PoolHook with
                        member _.Step(env, f, t) = step pool env f t }

            true

    /// Opt this host in to the worker pool (Phase 376): `start` starts one worker running a script
    /// that calls `serve`, and the pool starts `workers` of them, lazily, on the first step it takes.
    /// Answers `false`, and changes nothing, where this realm has no shared memory — a page served
    /// without `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy:
    /// require-corp` — so a host may call it unconditionally. From `true` on, the frame allocates its
    /// vectors over shared memory and `DataFrame.evalToPreparedAsync` hands each eligible step of at
    /// least `PoolRows` rows to the pool; every answer is the sequential member's, byte for byte.
    /// Opting in again replaces the pool.
    let optIn (start: unit -> MorselWorker) (workers: int) : bool =
        optInWith start workers PoolRows Kernels.MorselRows MorselHandOff.runSpan true

    /// Has this host opted in, on a realm with shared memory?
    let isActive () : bool = not (isNull current)

    /// Start the pool's workers now rather than on the first step it takes, and complete once every
    /// one has reported ready or been retired. Completes at once when the host has not opted in.
    let warm () : Async<unit> =
        if isNull current then
            async { return () }
        else
            let pool = current
            pool.Start()

            if pool.Settled() then
                async { return () }
            else
                Async.FromContinuations(fun (ok, _, _) ->
                    pool.WhenSettled(fun () ->
                        if pool.Settled() then
                            pool.WhenSettled(fun () -> ())
                            ok ()))
