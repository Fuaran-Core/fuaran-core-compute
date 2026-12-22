### The pipeline cards name every decimal refusal of an aggregate, and an overflow's remedy works

**What changed.** Card text only; no evaluation moves.

- **Refusals named.** `compute.agg-fn.weighted-sum`, `compute.agg-fn.weighted-mean` and
  `compute.agg-fn.weighted-variance` name the `OverflowError` of a decimal weight past the float range, beside that of
  a decimal value. Every aggregate's card names, under `AggError`, decimal text that is not a decimal.
- **Remedies.** Every `OverflowError` advised a cast to a wider type. That holds for an integer. It does not for a
  decimal past the float range, whose cast to float is refused `TypeError`, nor for a float. The aggregates, the
  `groupBy`, `pivot`, `bootstrap` and `fit` steps, the fit families and `dateTrunc` now each give a remedy for what
  overflows: multiply the column by one factor, and what that does to the answer; widen an integer; scale a fit's
  responses or predictors; truncate a date to a longer period. The card sweep carries out the aggregates' and
  `dateTrunc`'s remedies and pins their answers.
- `conformance/cards/compute-pipeline-cards.json` is re-exported.

**Class.** Patch: no `api/` row, wire byte, refusal text or conformance vector moves.

**What a consumer does.** Nothing is required.
