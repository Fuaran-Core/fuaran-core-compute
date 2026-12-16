## 0.54.0 — released 2026-12-16 as `v0.54.0`

**Breaking: seven packages leave this repository** (Phase 806). `Fuaran.Compute.Solvers`, `.Elementary`,
`.Distributions`, `.LinearAlgebra`, `.Regression`, `.GeometricAlgebra` and `.GeometricAlgebraOps` are not packed at
`0.54.0`; from `0.55.0` they are published under the same ids from repositories of their own, and
[the entry](phase-0806.md) says what a consumer does.

The five packages still produced here, `Fuaran.Compute.DataFrame`, `.ColumnOps`, `.PipelineQuery`, `.PipelineTree` and
`.Conformance`, move no public surface: each one's `api/` baseline reads as it did at `v0.53.0`. `0.53.0` is tagged, so
the first change in this slot (Phase 795) opened it at the next minor. Each change the slot carries is a file of its
own beside this one.
