### A value bound to a knot parameter that is no knot list is a `TypeError` naming the parameter: `ColExpr.InterpolateBound` (Phase 756, `D756.1`) — BREAKING, `union-widening` and `behaviour`

**This changes a RELEASED refusal.** `0.49.0` refuses a knot parameter bound to a value that is no knot list (an odd
count of cells, or a cell that is neither an `Int` nor a `Float`) `EvalError.UnboundParam`. `0.50.0` refuses it
`EvalError.TypeError`, naming the parameter and the shape it expected, as a scalar slot bound to a cell of the wrong
shape is refused. A parameter given no value at all is still `UnboundParam`, and a knot list that breaks the knot rule
is still `InvalidKnots`, word for word the literal's. The operator ruled this on 2026-11-29; `0.49.0` was released
before the ruling landed, and `D744.1` item 5 is corrected to say so.

**What changed.** `ColExpr` gains `InterpolateBound of ColExpr * name: string * value: Cell list * kind: InterpKind *
outside: InterpOutside`: the knot parameter `name`, bound to `value`. `ColExpr.substituteListParams` and
`Transform.substituteListParams` write it for `InterpolateParam` bound to cells that are no knot list, where `0.49.0`
left the parameter; a knot list is still bound into the literal `Interpolate`, byte for byte as before. The step refuses
it with its other static refusals, so an empty frame is refused as a full one, with the text `interpolate knots: param
'<name>' is bound to <shape>, not a knot list (an even count of int or float cells: x0, y0, x1, y1, ...)`, where
`<shape>` is `a list whose cell <k> is a <type> cell` or `<count> cells, an odd count`. One built by hand over a knot
list is that curve. Bound, it names no parameter to `paramsOf`; `PipelineQuery.paramReads` reads its operand only.
Wire: the parameter's document with the cells under `value`, each as a `lit` carries its cell:
`{"$type":"interpolate","expr":…,"kind":…,"outside":…,"param":"<name>","value":[…]}`; `value` without `param` is
`MalformedShape`.

**The class.** `ColExpr` gains a case (tag `#20`; no tag moves), so an exhaustive `match` over it stops compiling:
the surface guard classes `api/Fuaran.Compute.DataFrame.txt` `union-widening` against `v0.49.0`. The wire baselines of
`Fuaran.Compute.DataFrame`, `Fuaran.Compute.ColumnOps` and `Fuaran.Compute.PipelineQuery` gain one document each and
read `additive`. The refusal's move is a behavioural break. **It RIDES `0.50.0`**, which already stands one minor past
the newest tag.

**The law vectors.** `conformance/laws/transform-laws.json` moves two vectors and its `listParams` head member:
`list-params-8-curve-odd-count-unbound` and `list-params-9-curve-not-a-number-unbound` become
`list-params-8-curve-odd-count-refused` and `list-params-9-curve-not-a-number-refused`, expecting `TypeError`, with the
bound form as `expected.pipeline`. Every other vector, and every other law file, is byte-identical;
`list-params-10-curve-unbound` already pins the absent value as `UnboundParam`. `KnotParamConformance.laws` holds the
new refusal, its text, the empty frame and the bound form's codec.

**The pipeline wire specification.** `value` is a late member under the specification's §8 (the format version and
`compute-pipeline-sha256-v1` do not move), landing there in the same change-set (its D4): the §5.2 row, `value` on the
`interpolate` parameter branch of `schemas/v1/`, and `expr/interpolate-bound.json` with its manifest entry. A reader
that predates the member ignores it and reads the parameter as unbound, which is `0.49.0`'s refusal.

**What a consumer must do.** Add an `InterpolateBound` arm to any exhaustive `match` over `ColExpr`. A consumer that
substitutes and evaluates through this evaluator gets the new refusal with no change of its own; one that matched
`UnboundParam` to report a malformed curve value matches `TypeError`. A host that evaluates pipelines itself writes the
bound form when it substitutes a value that is no knot list, and refuses it as above.
