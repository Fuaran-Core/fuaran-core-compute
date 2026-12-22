### The pin rises to `Fuaran.Core.*` `0.49.2`: `effectiveN` answers over a decimal value of any size (Phase 17) — `behaviour`

**What changed.**

- **`FuaranCoreVersion` rises from `0.49.1` to `0.49.2`.** The `effectiveN` aggregate reads its values for presence
  only, so a decimal value past the float range no longer refuses it: over a decimal of 401 digits and a decimal of
  `1`, at weights of one, it answers `2`, where it was refused `OverflowError`. It still refuses a decimal weight past
  the float range (`OverflowError`), and decimal text that is not a decimal or a value column of no numbers
  (`AggError`). `weightedSum`, `weightedMean` and `weightedVariance` read the values themselves and refuse a decimal
  value past the float range as before.
- **Method card.** `compute.agg-fn.effective-n` says the values are read for presence only, names the weight as the
  decimal its `OverflowError` is about, with a remedy that works for one, and names decimal text that is not a decimal
  under `AggError`. `conformance/cards/compute-pipeline-cards.json` is re-exported, and no other card moves. The card
  sweep pins each refusal the card names.

**Class.** Patch: no `api/` row, wire byte, refusal text or conformance vector moves. The one answer that moves is
`effectiveN` over a decimal value past the float range, which was a refusal.

**What a consumer does.** Nothing is required. No parity vector covers this case, so a host with its own `effectiveN`
that refuses such a value still certifies, and differs from this evaluator until it reads presence only.
