### The pinned mathematics and the geometric algebra are no longer produced here; they continue under the same ids from their own repositories (Phase 806, D806.1) — BREAKING, `removal`

**What changed.**

- **Seven ids leave.** `Fuaran.Compute.Solvers`, `Fuaran.Compute.Elementary`, `Fuaran.Compute.Distributions`,
  `Fuaran.Compute.LinearAlgebra`, `Fuaran.Compute.Regression`, `Fuaran.Compute.GeometricAlgebra` and
  `Fuaran.Compute.GeometricAlgebraOps` were packed here through `0.53.0` and are not packed at `0.54.0`. From
  `0.55.0` the first five are published by
  [fuaran-compute-math](https://github.com/Fuaran-Core/fuaran-compute-math) and the last two by
  [fuaran-compute-geometric-algebra](https://github.com/Fuaran-Core/fuaran-compute-geometric-algebra), under the same
  ids, namespaces and public surfaces.
- **The dataframe takes the mathematics by package.** `Fuaran.Compute.DataFrame` depends on
  `Fuaran.Compute.Regression` and `Fuaran.Compute.Distributions` at `0.55.0`, which bring `LinearAlgebra`,
  `Elementary` and `Solvers` with them. No public member, wire byte or answer of the five packages produced here
  moves.

**What a consumer does.** Keep the package references and move the seven ids onto a version property of their own,
at `0.55.0` or later; keep the five ids produced here on this repository's version.
