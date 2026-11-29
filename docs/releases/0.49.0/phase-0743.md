### `Transform.sourcesOf`, `SchemaWalk.peerReadsOf`, `SchemaWalk.namesMustMatch` and `EvalError.kind` name what a step reads of its other tables and what an error is (Phase 743, `D743.1`) — additive

**What changed.** `Fuaran.Compute.DataFrame` gains four public functions, each total over its closed union with no
catch-all. `Transform.sourcesOf` answers the tables a step reads besides its input, in the order it names them (a
join's right source, a set operation's peer, a prediction's training rows or coefficient table). `SchemaWalk.peerReadsOf`
answers, for each of those tables, the columns the evaluator refuses as `EvalError.UnknownColumn` when that table
lacks them: a join's right keys, what a fit of a prediction's spec reads of its training rows, a coefficient table's
group keys, `term` and `estimate`, and nothing by name of a set operation's peer. `SchemaWalk.namesMustMatch` answers
the peer of a `Union`, an `Intersect` or an `Except`, whose column names the input's must equal in order, which the
evaluator refuses as `EvalError.JoinError` when they differ. `EvalError.kind` answers an error's case name, which
carries no detail. `PipelineQuery.namedSources` reads `Transform.sourcesOf` where it kept a private copy, and answers
what it answered. `SchemaWalkReadsConformance.laws` gains seven laws and a `peer` guard that certify the first three
against the evaluator's unresolved-source, unknown-column and `JoinError` refusals; its census row gains the `peer`
dimension. `api/Fuaran.Compute.DataFrame.txt` gains the four functions and the `EvalErrorModule` type, and loses
nothing; no other file under `api/` or `api/wire/` moves. Nothing that was published answers another bit, and every
file under `conformance/laws/` is byte-identical.

**What `D743.1` rules.** A join requires its right keys of its right source for every kind; all three set operations,
not only a union, require their input's names to equal their peer's; a prediction requires of its model exactly what
the evaluator reads of it; an error's kind is its case name.

**What a consumer must do.** Nothing. A consumer that checks a pipeline before running it, and keeps its own copy of
which sources a step names, what it requires of them, or each error's name, can delete the copy: admit the sources
`Transform.sourcesOf` lists, hold each entry of `SchemaWalk.peerReadsOf` against `SchemaWalk.ofSource` of its source,
compare the input's names with those of the table `SchemaWalk.namesMustMatch` names, and print `EvalError.kind`. A
consumer that compared names for a `Union` only will now also refuse a mismatched `Intersect` or `Except`, which the
evaluator already refused at evaluation.
