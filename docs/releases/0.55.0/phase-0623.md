### Every member of the pipeline has a method card, in `Fuaran.Compute.DataFrame.Describe` (Phase 623, D623.1) — a new package, and four answers of `Fuaran.Compute.DataFrame` corrected

**What changed.**

- **A new package.** `Fuaran.Compute.DataFrame.Describe`, above `Fuaran.Compute.DataFrame`, publishes a
  `method-card/v1` card for each of the pipeline's 84 members: every `Transform` step, aggregate, window function,
  scalar function, fit family and fit link. `PipelineCards.cards` lists them, `PipelineCards.card` finds one by id
  (`compute.transform.group-by`), and `PipelineCards.document` is the canonical document.
- **The record is Describe's.** The card record, its derivation, its hash and its roster law are
  `Fuaran.Compute.Describe`'s, taken by package at the mathematics pin. That pin rises from `0.55.0` to `0.57.0`.
- **What a card states is the evaluator's.** Each function card's answer type, by its argument's type, is read
  from the evaluator. Each card names every refusal the evaluator answers for its member over a wide sweep, and the
  suite goes red on one it leaves out or names in vain, and on any exception. The limits a card states (the float
  window totals past the range, stddev's and effective-n's lower ends) are pinned from both sides.
- **Four answers corrected in `Fuaran.Compute.DataFrame`.** No member's signature moves (the surface guard reads the
  assembly unchanged), and every input whose arithmetic stayed in the float range answers the same bits:
  - `round` of 0.49999999999999994 answers 0 (it answered 1), of its negative -0 (it answered -1), and of an odd
    whole float between 2^52 and 2^53 in magnitude the float itself (it answered the next one away from zero).
  - `abs` of the least int32 is refused, `OverflowError` (it threw `System.OverflowException` on .NET).
  - `rollingMean` of a window whose total leaves the float range while every value is finite answers the mean (it
    answered infinity): 1.7e308 three times answers 1.6999999999999997e308.
  - `kmeans` over values whose arithmetic leaves the float range clusters them as it clusters the same values at a
    common power of two: it no longer throws when standardising (9e307, 9e307, 1, 2), no longer reads a feature
    whose squares leave the range in either direction as zero, and no longer clusters 1e300 .. 4e300 as 1, 1, 1, 2.
    A within-cluster sum of squares truly past the range answers infinity.
- **A committed card document.** `conformance/cards/compute-pipeline-cards.json` is written by `--emit-laws`, with
  the extract of law vectors the examples are drawn from, and held fresh by the suite. The format's schemas are pinned
  beside it at `method-card-v1/`.

- **No partitioned window answered wrongly.** A report that `Window` partitioned by a key answered differently
  between calls in `0.54.0` traced to how its probe built the key column, not to the evaluator: on 64-bit ARM the
  .NET 10 JIT's optimised code for `Int(k % 2)` inside a list expression can answer -1 for an odd `k`. A consumer on
  `0.54.0` need not act on the evaluator's account; one that builds cells that way on ARM64 should check its own
  data. The suite now evaluates every keyed step thousands of times in one process and requires one answer.

**What a consumer does.** Nothing, unless it wants the cards: then it references the new package. No member of an
existing package and no wire byte moves. A consumer that recorded one of the four corrected answers above records
the new one; a consumer that caught the exception from `abs` or `kmeans` receives the named refusal or the answer. A consumer that pins the mathematics itself moves that pin to
`0.57.0` with this release.
