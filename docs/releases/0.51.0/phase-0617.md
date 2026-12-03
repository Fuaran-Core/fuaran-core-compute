### Weighted aggregates and the effective n: `weightedSum`, `weightedMean`, `weightedVariance` and `effectiveN` over a weight column an `Agg` names (Phase 617, `D617.1`) — BREAKING, `union-widening` and `record-widening`

**What changed.** `AggFn` (Core `0.47.0`) gains `WeightedSum`, `WeightedMean`, `WeightedVariance` and `EffectiveN`,
and `Agg` gains `Weight: string option`, the column a weighted aggregate reads its weights from. A `GroupBy` or a
`Bootstrap` evaluates the four through Core's `Column.aggregateWeighted`; the typed stream defers them to the
reference fold, and the incremental layer recomputes a dirty group's value as it does `Mean` and `StdDev`. A weighted
function with no weight, a weight on any other function, and a weighted function in a `Pivot` are refused by name.
The wire document of an aggregate gains `"weight"`, written only when it names one, so no existing pipeline's bytes
or hash move. `DataFrame.aggregateUnit` takes the weight's unit as a third argument; `DataFrame.aggregateCellsWeighted`
and `DataFrame.aggregateWeightRefusal` are new.

**The class.** A closed union gaining cases and a record gaining a field are breaking. `0.50.1` is tagged, so this
change advanced the slot to `0.51.0`. `Fuaran.Core.*` is raised to `0.47.1`, which carries the four cases (Core's
`v0.47.0` was tagged and never published; `0.47.1` publishes its content).

**The vectors.** `conformance/laws/transform-laws.json` gains the weighted rows (weights of one, equal weights, a
`1e-6`–`1e6` span and a design-weight base) and the kit version `0.51.0`; no existing row moves.

**What a consumer must do.** Every `Agg` record expression gains `Weight = None` (or a weight column for the four);
every exhaustive match over `AggFn` gains the four cases; a call to `DataFrame.aggregateUnit` gains a third argument
(`None` for an unweighted aggregate). A host that transcribes the aggregate wire reads the optional `weight` member.
