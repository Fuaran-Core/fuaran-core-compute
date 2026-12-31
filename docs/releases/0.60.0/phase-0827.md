### A decimal holds at most 4096 digits (Phase 827, D827.1) — BREAKING, `behaviour`

**This changes existing answers.** An exact decimal operation whose operand or answer has more than 4096 digits is refused
with `OverflowError`. Before, it was computed, whatever it cost: a product of two 100,000-digit decimals took 16 seconds.

**What counts.** The digits of the canonical text. The sign, the point, and the zeros the canonical form does not write
(`007`, `1.500`) are free. The `0` of `0.5` is a digit.

| Expression or step | Before | Now |
|---|---|---|
| a product of two decimals of 2,048 digits | answered | the same |
| a product, sum, difference or quotient of more than 4096 digits | answered | `OverflowError` |
| any of them, a rounding, a remainder or `abs`, over an operand past the limit | answered | `OverflowError` |
| a cast of a decimal past the limit to a number, or of such a text to `decimal` | answered | `OverflowError` |
| a `sum` whose total is past the limit | answered | `OverflowError` |
| any aggregate over a cell past the limit | answered | `AggError`, naming the limit |
| a `cumulSum` or `rollingSum` with a row's total past the limit | answered | `OverflowError` |
| a pipeline literal past the limit | decoded | refused by the codec |

**A sum does not depend on the order of the rows.** Only the total a group answers is held to the limit, never the total so
far.

**A refused row is no longer passed over.** A `cumulSum` or a `rollingSum` over a cell whose text is no decimal skipped it. It
is refused, as `sum` refuses it.

**The planner.** `Plan.isTotal` now answers `false` for a sum, a difference or a product over a decimal, and for a quotient
with a decimal operand. A filter written after such a derive is no longer moved ahead of it, so the derive is computed over
every row, and a row it refuses is not hidden.

**The class.** No public signature or wire byte moves, and `api/` is unchanged: a `behaviour` change. `0.59.0` is tagged, so
the slot opens at `0.60.0`. `transform-laws.json` moves in its version stamp only. The method cards of the steps and
functions that can now refuse say so.

**What a consumer does.**

- *Nothing*, where no decimal comes near 4096 digits.
- *Round between steps*, where a pipeline multiplies a decimal by itself step after step:
  `Rounded(e, { Scale = Slot.Lit 20; Mode = RoundingMode.HalfEven })` brings it back to 20 places.
- *Write the filter first*, where a derive over decimals followed a filter for speed.
