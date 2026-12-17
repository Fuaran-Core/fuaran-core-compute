### Every member of the pipeline has a method card, in `Fuaran.Compute.DataFrame.Describe` (Phase 623, D623.1) — additive, within the new package

**What changed.**

- **A new package.** `Fuaran.Compute.DataFrame.Describe`, above `Fuaran.Compute.DataFrame`, publishes a
  `method-card/v1` card for each of the pipeline's 84 members: every `Transform` step, aggregate, window function,
  scalar function, fit family and fit link. `PipelineCards.cards` lists them, `PipelineCards.card` finds one by id
  (`compute.transform.group-by`), and `PipelineCards.document` is the canonical document.
- **The record is Describe's.** The card record, its derivation, its hash and its roster law are
  `Fuaran.Compute.Describe`'s, taken by package at the mathematics pin. That pin rises from `0.55.0` to `0.57.0`.
- **What a card states is the evaluator's.** Each function card's answer type, by its argument's type, is read
  from the evaluator. Each card names every refusal the evaluator answers for its member over a wide sweep, and the
  suite goes red on one it leaves out or names in vain. The limits a card states (round's two failing kinds of
  float, the float window totals past the range, stddev's and effective-n's lower ends) are pinned from both sides.
- **A committed card document.** `conformance/cards/compute-pipeline-cards.json` is written by `--emit-laws`, with
  the extract of law vectors the examples are drawn from, and held fresh by the suite. The format's schemas are pinned
  beside it at `method-card-v1/`.

**What a consumer does.** Nothing, unless it wants the cards: then it references the new package. No member of an
existing package, no wire byte and no answer moves. A consumer that pins the mathematics itself moves that pin to
`0.57.0` with this release.
