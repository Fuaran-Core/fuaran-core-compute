### A cast refuses an instant its target unit cannot hold (Phase 34, D34.1) — BREAKING, `behaviour`

**This changes existing answers.** A cast of an instant to a timestamp type is refused `TypeError` where the instant's
fraction is finer than the target unit holds. Before, the instant was kept whole in the coarser column. Written out,
that table was refused on read.

| Instant | Cast to | Before | Now |
|---|---|---|---|
| `2024-01-05T10:20:30.123Z` | `timestamp` | `2024-01-05T10:20:30.123Z` | refused |
| `2024-01-05T10:20:30.123456Z` | `timestamp_ms` | `2024-01-05T10:20:30.123456Z` | refused |
| `2024-01-05T10:20:30.123456789Z` | `timestamp_us` | `2024-01-05T10:20:30.123456789Z` | refused |
| `2024-01-05T10:20:30Z` | `timestamp` | `2024-01-05T10:20:30Z` | the same |

The refusal names the coarsest unit that holds the value: `cannot cast '2024-01-05T10:20:30.123Z' to timestamp: a
timestamp value's fraction is finer than the target unit holds: timestamp_ms or finer is needed`.

**The value decides, not the column's type.** A `timestamp_ns` column whose instants are whole seconds still casts to
`timestamp`. One instant that does not fit refuses the step.

**Refused also where the answer could be read.** The cast is refused wherever it stands: inside a comparison, a
`coalesce`, a filter or a group key, under `isNull`, and where it is cast on to a finer unit, a string or a date. Those
pipelines answered before, because the coarser column was never written out.

**Unchanged.** A cast to a unit that holds the instant, a null, a cast of an instant to a string or a date, and every
cast from a string, which already refused a finer text in words of its own.

**The planner.** A filter no longer moves ahead of a `derive` that casts an instant to a coarser unit, nor does a filter
that makes such a cast move ahead of a sort: the cast can now fail, and moving a filter past it could hide the refusal.
It still moves past a cast to the same or a finer unit.

**The vectors.** `conformance/laws/dataframe-parity.json` gains twelve vectors, appended after every earlier one, which
is byte-identical: for each of the six pairs of a unit and a coarser one, a refusal of one value and an answer beside it.
`transform-laws.json` moves in its version stamp only.

**The class.** No public signature or wire byte moves, and `api/` is unchanged. What a consumer can observe is a refusal
of a cast that was answered: a `behaviour` change. `0.57.1` is tagged, so the slot opens at `0.58.0`.

**What a consumer does.**

- *To keep the fraction*, cast to the unit the refusal names, or a finer one. `timestamp_ns` holds every instant.
- *To drop it*, say so: cast to a string, keep the first 19 characters, put the `Z` back and cast that to `timestamp`. In
  the F# algebra, over a column `t`:

  ```fsharp
  Cast(
      TimestampType TimeUnit.Seconds,
      ApplyFn(Concat, [ ApplyFn(Substr, [ Cast(StringType, Col "t"); Lit(Int 0); Lit(Int 19) ]); Lit(Str "Z") ])
  )
  ```

  A null stays null. `dateTrunc` does not do this: its finest unit is `day`, and it answers a date.
- *To compare two instants*, compare them without a cast. A comparison reads instants of any two units.
- A host that certifies against the vectors reproduces the twelve new ones.
