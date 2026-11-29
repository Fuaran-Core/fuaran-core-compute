### `Incremental.refresh` no longer reuses a prior result over a `Predict` whose named model table moved — fix

**What changed.** A pipeline whose `Predict` reads its model from a named table (`PredictModel.Training (Ref "m")` or
`PredictModel.Coefficients (Ref "c")`) was treated by the incremental seam as reading no outside table. When the source
did not move, the delta was quiet and only the model table changed, `Incremental.refresh` took `ReusedPrior` and
returned the earlier predictions. It now asks `Transform.sourcesOf` which tables a step reads, as it does for a join and
the set operations, so such a pipeline takes the ordinary path, resolves the table and answers over it as it now
stands. Nothing else changes: a pipeline whose named tables did not move still costs what it cost, and no file under
`api/` or `conformance/laws/` moves. `DataFrameConformance`'s generated join now draws one or two key pairs, so the
schema-walk laws can tell a port that reads every key pair from one that reads only the first.

**What a consumer must do.** Nothing. A consumer that refreshes a pipeline with a named model table and kept its own
guard against the stale answer can delete the guard.
