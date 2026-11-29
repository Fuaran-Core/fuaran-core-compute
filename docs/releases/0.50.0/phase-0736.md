### The top-level modules of `DataFrame.fs` move to files of their own (Phase 736, `D736.1`) — none, no package surface moves

**What changed.** `src/Fuaran.Compute.DataFrame/DataFrame.fs` holds the reference evaluator, `module DataFrame`, and
nothing else. What stood around it moved unchanged to five files of its project, in the order it was declared: the
algebra's vocabulary (`ColExpr`, `Transform`, every type they carry and their modules) to `Algebra.fs`; the error
envelope, the interpolated curves, function expansion, `Change`, `RowAccess` and `DecimalArith` to `EvalSupport.fs`;
the static schema walk to `SchemaWalk.fs`; the wire codec to `DataFrameCodec.fs`; and the step as data with the
worker pool to `WorkerPool.fs`. [`D736.1`](../../decisions/D0736.1.md) records each file, its place in the compile
order and the dependency that puts it there. The proof models' headers name the files they model.

**For a consumer, nothing.** No namespace, module name, signature, body or wire byte moves: every baseline under
`api/` and `api/wire/` and every law vector under `conformance/` is unchanged, and the package's method bodies are
the ones it had, measured as `D736.1` item 5 says. A project that compiles these sources takes them through the
package's project file, whose compile order is the one build file that changed.
