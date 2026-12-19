## 0.55.0 — released 2026-12-19 as `v0.55.0`

**Breaking: `Transform` and `EvalError` each gain a case** (Phase 852): the `Lttb` and `EnvelopeBin` visual
downsampling steps, and [the entry](phase-0852.md) says what a consumer that matches either union does. **A new
package**, `Fuaran.Compute.DataFrame.Describe`, publishes a method card for every member of the pipeline, and four
answers of `Fuaran.Compute.DataFrame` are corrected: `round`, integer `abs`, a rolling mean and `kmeans` past the
float range (Phase 623, [the entry](phase-0623.md)). The pinned mathematics moves to `0.57.0` with it.

`0.54.0` is tagged, so the first change in this slot (Phase 623) opened it at the next minor. Each change the slot
carries is a file of its own beside this one.
