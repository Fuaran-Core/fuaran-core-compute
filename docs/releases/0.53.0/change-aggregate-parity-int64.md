### The aggregate-parity law draws a 64-bit integer column — ADDITIVE, `behaviour`

**What changed.**

- **The draw.** `Conformance.aggregateParityLaws` drew a column of type int, float or decimal. It now draws
  `Int64Type` as a fourth kind, with null cells as the other types have. Its present cells lie past 2^53, where a
  float would lose a digit, and one in four sits at the top of the range, so a sum overflows. Both sides (`Column.aggregate`
  and a single-group `GroupBy`) must then agree on the error, as the law already maps an error on both sides.
- **The guard.** The family now carries a second sample-adequacy law, `int64 column`, beside `decimal column`: the
  sample must reach at least one 64-bit integer column holding a present cell. `Conformance.aggregateParityLaws` is
  declared `Guarded [ "decimal column"; "int64 column" ]` in the family census.

**The class.** No public signature moves, so the `Public surface` family reads no drift and no `api/` baseline
changes. The family's report gains one law, and its sample for a given seed changes: the column kind is now a
four-way draw, so a seed replays different columns from `0.52.0`.

**The vectors.** No law vector moves.

**What a consumer must do.** A consumer that calls `aggregateParityLaws` with its own iteration count must give it a
sample that reaches an int64 column: at four kinds drawn evenly, a column of that kind with a present cell turns up
within about ten iterations, and `200`, the count the kit's own tests use, reaches dozens. A count of a few
iterations may now read the new guard red.
