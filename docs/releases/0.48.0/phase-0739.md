### `SchemaWalk.readsOf` names the input columns a step requires, and `Transform.verbName` names its verb (Phase 739, `D739.1`) — additive

**What changed.** `Fuaran.Compute.DataFrame` gains two public functions, each total over `Transform` with no
catch-all. `SchemaWalk.readsOf` answers the input columns a step requires: exactly the names whose absence the
evaluator refuses as `EvalError.UnknownColumn`, distinct, in the order the step names them, through every node of
every expression the step carries. `Transform.verbName` answers the step's verb as its wire tag (`"groupBy"`,
`"kmeans"`). The planner's report and the incremental seam's fall-back reasons read it where each kept a private
copy, and say what they said. `Fuaran.Compute.Conformance` gains the family that certifies the reads,
`SchemaWalkReadsConformance.laws`, with its roster, census and refusal-audit rows. `api/Fuaran.Compute.DataFrame.txt`
gains the two functions and `api/Fuaran.Compute.Conformance.txt` the family; both lose nothing, and no other file
under `api/` or `api/wire/` moves. Nothing that was published answers another bit, and every file under
`conformance/laws/` is byte-identical.

**What `D739.1` rules.** A `Sort` key and a `Window` partition and order key are refused by name when absent, so they
are required; a ranking window function never reads its `Of`; an expression's columns are required although the
evaluator raises one only where an evaluation reaches it; a key held in a param is named once it is bound; a step's
other table (a join's right source, a set operation's peer, a prediction's model) is not its input.

**What a consumer must do.** Nothing. A consumer that checks a pipeline before running it, and keeps its own copy of
which columns each verb reads or of each verb's name, can delete the copy: hold `SchemaWalk.readsOf step` against the
knowledge `SchemaWalk.ofTransform` answers before that step, and name the step `Transform.verbName step`. A verb this
package adds is then answered here, and the consumer's build does not move.
