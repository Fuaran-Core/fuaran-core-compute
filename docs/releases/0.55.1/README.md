## 0.55.1 — released 2026-12-22 as `v0.55.1`

**Corrected answers over very small, very large and very long numbers**: the standard deviation, the effective sample
size and the negative binomial fit ([Phase 14](phase-0014.md), [Phase 17](phase-0017.md)). The method cards of the
aggregates name every decimal refusal, and an overflow's remedy works ([the entry](change-overflow-remedies.md)).

`0.55.0` is tagged, so this slot opens at the next patch for Phase 14: the pins rise to `Fuaran.Core.*` `0.49.2`
and `Fuaran.Compute.*` `0.57.1`, which correct the standard deviation and effective sample size over very small
values, the effective sample size over a decimal value of any size, and the negative binomial fit at large counts.
No package's public surface moves.
