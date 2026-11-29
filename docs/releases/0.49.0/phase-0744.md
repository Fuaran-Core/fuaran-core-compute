### `Interpolate` reads its knots from a named parameter: `ColExpr.InterpolateParam` (Phase 744, `D744.1`) — BREAKING, `union-widening`

**What changed.** `ColExpr` gains `InterpolateParam of ColExpr * name: string * kind: InterpKind * outside:
InterpOutside`: a curve whose knots are a LIST-valued named parameter. It is to `Interpolate` what `InParam` is to
`InList`. `ColExpr.substituteListParams` and `Transform.substituteListParams` bind it from a list of cells read two to
a knot, `x0, y0, x1, y1, …`, each an `Int` (read as its float) or a `Float`, into the literal `Interpolate`, whose knot
rule the step applies when it resolves (`InvalidKnots`, with the literal's text). A value of any other shape binds
nothing, and evaluation refuses the parameter `UnboundParam`, as it refuses one left unbound. `ColExpr.paramsOf` and
`Transform.paramsOf` name it; `PipelineQuery.paramReads` reads it as a list of floats, and `PipelineQuery.substitute`
binds it from every binding of its name, in order. Wire: `{"$type":"interpolate","expr":…,"kind":…,"outside":…,
"param":"<name>"}`, the literal's tag with `param` in place of `knots`, exactly one of the two.
`Fuaran.Compute.Conformance` gains `KnotParamConformance.laws`.

**The class.** `ColExpr` gains a case, so an exhaustive `match` over it stops compiling (`union-widening`); the surface
guard classes the move from the regenerated `api/Fuaran.Compute.DataFrame.txt`, and the new case takes the next tag,
so no case's tag moves. `api/Fuaran.Compute.Conformance.txt` gains the law family (additive). The wire baselines of
`Fuaran.Compute.DataFrame`, `Fuaran.Compute.ColumnOps` and `Fuaran.Compute.PipelineQuery` gain one document each
(additive; no existing document's bytes moved). **It RIDES `0.49.0`.** The slot is untagged and publicly unpinned and
stands one minor past the newest tag (`v0.48.0`); before 1.0 that minor is the breaking signal, so a second one would
tell a consumer nothing the first does not.

**The law vectors.** `conformance/laws/transform-laws.json` gains eleven `listParams` vectors, a third case kind,
placed after the `evalPipeline` vectors and before the `columnOp` ones so the file only gains lines, and a
`listParams` head member describing them: every kind under every outside rule over the curve shapes' knots and
probes, then a single knot and a repeated `x` (`InvalidKnots`), an odd count, a cell that is no number and no binding
(`UnboundParam`). Each records the substituted pipeline's wire string, which is the literal pipeline's, and the
parameters the input reads. Every earlier vector is byte-identical. A host that does not yet read the parameter form
reports these vectors as unsupported rather than skipping them.

**The pipeline wire specification.** The member is additive under the specification's §8 (a late member; the format
version and `compute-pipeline-sha256-v1` do not move), and lands there in the same change-set (its D4): the text's
§5.2 row, a second `interpolate` branch in `schemas/v1/`, and `expr/interpolate-param.json` with its manifest entry.

**What a consumer must do.** Add an `InterpolateParam` arm to any exhaustive `match` over `ColExpr`. A consumer that
hands pipelines to this evaluator and matches none changes nothing. A host that binds a curve control's value binds
its knots as the cells `x0, y0, x1, y1, …` beside its other list parameters.
