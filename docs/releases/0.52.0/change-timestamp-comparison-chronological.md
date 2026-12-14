### Two timestamps compare chronologically wherever a pipeline orders them — BREAKING, `behaviour`

**What changed.**

- **The comparison.** Two `Timestamp` cells compare as instants: `DataFrame.compareCells` answers
  `Cell.compare`, and the two compiled comparison paths call `TemporalText.compareInstants`. Before, all three
  compared the canonical text ordinally, and `'Z'` sorts after `'.'`: the whole second
  `2026-06-02T09:30:15Z` ordered after `2026-06-02T09:30:15.123Z`, an instant later in that same second. Two
  instants written to the same number of fraction digits compared correctly before and compare the same now.
- **Where it shows.** Every operation that orders two timestamps: the six comparisons in a `Filter` or a
  `Derive` (the typed path and the boxed one), `Least` and `Greatest`, a `GroupBy`'s `Min` and `Max`,
  `CumulMin` and `CumulMax`, and `Sort`. Strings and dates are unchanged: a date's text is fixed-width, so its
  ordinal order is its chronological order.

**The class.** No public signature moves, so the `Public surface` family reads no drift. The change is breaking
in behaviour: a pipeline over timestamps of mixed fraction lengths answers differently from `0.51.0`, in the
order `Cell.compare` and a sorted timestamp vector already gave. The slot is already a breaking minor
(Phase 780), so the version does not move.

**The vectors.** No law vector moves. `tests/Fuaran.Core.Compute.Tests/TimestampCompareTests.fs` pins the order
on each path named above.

**What a consumer must do.** Nothing, unless it relied on the old order. A port that compares timestamp text
ordinally has the same defect wherever it admits fraction digits of differing length, and compares the instants
instead.
