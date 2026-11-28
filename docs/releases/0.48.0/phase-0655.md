### Below a parameter sum of 128 the incomplete beta function's small values are computed, not subtracted from one, and its accuracy there is stated for every corner (Phase 655, `D655.1`) — none, `behaviour`

No signature moves, so this change RIDES `0.48.0`: every baseline under `api/` and `api/wire/` is unchanged.

**What changed.** `Special.regularizedBeta` and `Special.regularizedBetaComplement` of
`Fuaran.Compute.Elementary` answered one minus a value near one, below a parameter sum of `128`, wherever a
parameter below one put the small member of the pair `(I, 1 − I)` on the far side of the switch: the function
beyond `x = 0.99` with `b < 1`, the complement below `x = 0.01` with `a < 1`, and either wherever Gauss's series
was not read. On a sample that draws every corner below that sum (57,000 inputs) the function was up to
6,390,000 units in the last place from a fifty-digit reference and the complement up to 11,200,000; the two
inverses, which solve on those values, were up to 4,450,000 out and answered `nan` on four inputs. The small
member is now the function's own series from one, which is what it has been from a sum of `128` since
`0.45.0`: one rule on both sides. On the same sample the function and the complement are within 221 units
where the value is at least `1e-10` (35 at the 99th percentile, 3.9 on average), and the inverses within 414
where the root is (29 and 2.6), with no `nan`. The decision, the audit by range, what was measured and not
repaired, and the candidates are [`D655.1`](../../decisions/D0655.1.md); the measurement is
`benchmarks/results/2026-11-28-snapdragon-x1e80100-phase-655.md`.

**What answers other bits.** `Special.regularizedBeta`, `Special.regularizedBetaComplement` and the two inverses
where the parameters sum below `128`, one of them is below one, and the value read is the small member of the pair
with the other above one half: 5,810 of the sample's 45,000 function and complement inputs and 669 of its 12,000
inverse inputs. Every input below `128` that does not meet that condition answers the bits it answered, and so
does every input with a sum of `128` or more, with one exception: an argument so small that its product with the
second parameter is below the smallest normal double (an `x` below `2.3e-308 / b`), where the series read from
`128` lost its accuracy to that product's few bits and now reads two logarithms. `StudentT.cdf`,
`StudentT.quantile`, `FisherF.cdf` and `FisherF.quantile` of `Fuaran.Compute.Distributions` answer other bits
where they read such a value (the t's second parameter is one half): five vectors of
`conformance/laws/distributions-laws.json` move, by 2 units at the most where one moves away from its reference
and by 24 where one moves towards it, and `D655.1` lists them. No vector of
`conformance/laws/elementary-laws.json` moves; it gains 23 (22 whose ids hold `under-128`, and
`beta-comp-corner-subnormal-x`) and one head member. `transform-laws.json`, `regression-laws.json` and every other
law file are byte-identical, so no interval `Predict` answers in those vectors moved. `Normal`, `ChiSquare` and
every other function of `Special` answer the bits they answered.

**For a consumer.** Nothing to change. A host that transcribes `Special` re-transcribes
`regularizedBetaBoth` and `betaUpperSmall` and drops Gauss's series (`betaSeries`), which nothing reads now; the
vectors above say whether it has. A consumer that worked round the loss by calling the mirrored function
(`regularizedBeta b a (1 − x)` for a small complement) may stop: the two now agree within the function's own
error wherever `1 − x` is exact.
