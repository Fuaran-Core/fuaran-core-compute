### The pins rise to `Fuaran.Core.*` `0.49.1` and `Fuaran.Compute.*` `0.57.1`: spread, effective sample size and the negative binomial at large counts answer the corrected figures (Phase 14, D14.1)

**What changed.**

- **`FuaranCoreVersion` rises from `0.48.0` to `0.49.1`.** The `stddev` aggregate keeps a small deviation's bits:
  where the mean of the squared deviations falls below the normal range, the same formula runs again over the values
  scaled by a power of two. `1e-200` and `3e-200` answer `1e-200`, where they answered `0`. The `effectiveN` aggregate
  answers across the weights' whole range: two weights of `1e-200`, or of `1e300`, answer `2`, where both were
  refused `OverflowError`. Its only remaining refusal past the range is a decimal weight past the float range. Every
  answer the plain formula gave inside the normal range keeps its bits.
- **`FuaranComputeMathVersion` rises from `0.57.0` to `0.57.1`.** The negative binomial with theta estimated answers,
  or is refused by name, in bounded time at any count. A fit at counts near `1e6` took seconds, and one near `1e10`
  never answered. At large counts a fit can be refused `FitError` (not converged), with theta fixed or estimated: from
  counts near `1e7`, sooner at a small theta, and not steadily in the counts; near `1e300` it is refused `OverflowError`.
  With theta fixed this is the behaviour of `0.57.0` too. A fit whose counts all lie below `2^10` answers the same bits as before, and a fit holding a
  larger count answers slightly differently.
- **Method cards.** `compute.agg-fn.stddev`, `compute.agg-fn.effective-n` and `compute.fit-family.negative-binomial`
  state the corrected behaviour and its limits, and `compute.agg-fn.weighted-sum`, `compute.agg-fn.weighted-mean` and
  `compute.agg-fn.weighted-variance` now name the refusal of a decimal value past the float range, which they already
  made; `conformance/cards/compute-pipeline-cards.json` is re-exported. Every card example reproduces unchanged.
- **Parity vectors.** `conformance/laws/dataframe-parity.json` gains `stddev-small-values` and
  `effectiven-small-weights`, appended after every earlier vector, which is byte-identical. `transform-laws.json` does
  not move.

**Class.** Patch: no `api/` row, wire byte or refusal text moves. An answer moves only where the earlier packages
lost a small value, refused a representable `effectiveN`, or fitted a count of `2^10` or more.

**What a consumer does.** A host certifying against `dataframe-parity.json` reproduces the two new vectors. Their
answers are the corrected ones, including `3.0000000000000004` and `1.5999999999999999` for the `effectiveN`
groups.
