### A shape that wraps an int is refused before it is allocated, the batch factorizations scale `v` out of range, and the column-op codec refuses a member it does not define (Phase 780) — BREAKING, `behaviour`

**What changed.**

- **Allocation.** `Matrix.init`, `Matrix.ofColumns`, `Blas.gemm` and `Blas.gram` form the element count of
  their result in 64 bits and raise `ArgumentOutOfRangeException`, naming the operation and the shape, when it
  passes `0x7FFFFFC7`, the most elements one .NET array of floats holds. Before, `rows * cols` wrapped: a
  `65536` by `65537` shape allocated `65536` elements and failed on its first write past them with
  `IndexOutOfRangeException` (or `ArgumentException` from `gemm`'s copy), after calling `init`'s function.
  `Matrix.transpose` and `QR`'s working copy read a matrix that already holds its elements, so their count
  cannot wrap, and they are unchanged.
- **The batch factorizations.** `QR.householder` and `QR.pivoted` form each step's `v · v` as before. Where it
  overflows, or falls below the least normal float, `v` is rebuilt divided by the largest magnitude in its
  column (`v₀ = a[k,k] / m + σα / m`) and `v · v` formed again; nothing else in the step changes. Every
  `v · v` in the normal range takes the old path, so every answer that never left that range is the same bits:
  the committed vectors are unchanged and a power-of-two rescaling law holds R bit for bit. Before, a dense
  matrix near `1e160` and the `2 × 2` identity at `1e-170` were refused `NotFinite` (an `∞ / ∞` or `0 / 0` in the
  reflection), and a dense matrix near `1e-160` answered R with five digits lost to a subnormal `v · v`.
- **The column-op codec.** `ColumnOps.decode` and `ColumnOps.decodeJson` refuse a member the op does not define,
  at every position this codec reads itself: the op object (each kind's members and `$type`), a column
  (`name`, `type`, `cells`), a row entry (`col`, `value`) and a cell (`$type`, and `v` except under `Null`).
  The refusal is `unknown member: <name> in <where>`. Before, each of those was read past. A step of an
  `applyTransform` pipeline is read by the dataframe codec and keeps that codec's rule: whether the hosted slot
  keeps, reads past or refuses such a member is the open design question of `fuaran-core#742`.

**The class.** No public signature moves, so the `Public surface` family reads no drift. The change is breaking in
behaviour: the codec refuses wire text `0.51.0` accepted, and the four allocating operations raise a different
exception type. `0.51.0` is tagged, so the slot opened at `0.52.0`.

**The vectors.** `conformance/laws/linear-algebra-laws.json` gains seven rows after `pivoted-largest-first`:
`householder-near-overflow`, `householder-near-underflow`, `householder-identity-1e160`,
`householder-identity-1e-160`, `householder-identity-1e-170`, `pivoted-near-overflow` and
`pivoted-near-underflow`, and its description a sentence naming the rule. No existing row moves. No law vector
pins the codec's refusal: the cross-host rule for an undefined member waits on `fuaran-core#742`.

**What a consumer must do.** A producer of column ops writes only the members the op defines, as
`ColumnOps.encode` does. A port of the batch factorizations adds the out-of-range step to answer the seven new
rows. A caller that caught `IndexOutOfRangeException` from an oversized shape catches
`ArgumentOutOfRangeException`.
