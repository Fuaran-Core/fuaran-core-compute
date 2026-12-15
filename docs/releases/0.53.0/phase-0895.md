### The evaluator computes over the substrate's 64-bit integer: exact where closed, refused by name where not, never a float in silence and never wrapped (Phase 895) — additive (wire), `behaviour`; the substrate floor rises to `Fuaran.Core.*` `0.48.0`

**What changed.**

- **The pin.** `Fuaran.Core` is raised to `0.48.0`, which adds the column type `Int64Type` (wire tag `int64`), the
  cell `Int64` and the typed vector `Int64s`. Every match on the three in this repository gains a stated arm
  (`docs/decisions/D0895.1.md`); none reaches the new case through a wildcard.
- **Comparison, order and keys.** A 64-bit integer compares exactly with a 64-bit integer, an `Int` and a `Decimal`,
  past 2^53 included, and is refused beside a `Float`. As a join, set-verb or grouping key, and in `Distinct`, it
  matches only a 64-bit integer, as a decimal matches only a decimal.
- **Arithmetic and functions.** With an `Int` or a 64-bit integer, `Add`, `Sub`, `Mul` and `Mod` answer a 64-bit
  integer; with a `Decimal`, the exact decimal; with a `Float`, a refusal by name. `Div` is refused, naming
  `Cast(float, …)` and `Quotient`. `Abs`, `Round`, `Floor`, `Ceil` and an integer `Pow` answer a 64-bit integer;
  `Sqrt`, `Exp`, `Ln`, `Log10` and `Interpolate` are refused, naming the cast. Every result past the 64-bit range is
  `OverflowError` naming the exact result; nothing wraps.
- **Casts.** Both directions, as D895.1 item 6 states: into the type from an int, a bool, a decimal, a finite float
  and canonical digits; out of it to an int inside the 32-bit range, a decimal, a string, a bool, and to a float only
  when the pipeline casts.
- **Aggregates and windows.** `Sum` is exact and refuses past the range; `Count` and `CountDistinct` stay `Int`.
  `CumulSum` and `RollingSum` over a 64-bit integer column answer exact 64-bit integers.
- **The frame, the codecs and the incremental state.** The frame carries the column boxed, outside the float fast
  paths. The pipeline codec reads and writes the specification's cell and cast tag, the column-op codec and the
  incremental state's codec write the digits as a string.

**Unchanged.** A `Count`, and arithmetic and a `Sum` over an `Int`, answer exactly what they answered before. The
canonical bytes of every earlier pipeline, and every earlier vector of `transform-laws.json` and
`dataframe-parity.json`, are unchanged.

**The specification.** This repository's emission of the pipeline specification's corpus gains the type's twelve
vectors, byte for byte the corpus the specification commits.

**The laws.** `transform-laws.json` gains twenty-seven `int64-` vectors and `dataframe-parity.json` four cases. The
node leg holds the `int64-` answers under Fable, where an `int64` is a BigInt, equal to .NET's line for line.

**What a consumer must do.** A host certifying against `transform-laws.json` or `dataframe-parity.json` reads the
`int64` column and the `Int64` cell, and answers each rule D895.1 states. A consumer pinning `Fuaran.Core` raises it to
`0.48.0` with this version.
