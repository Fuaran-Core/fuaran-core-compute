### The parity vectors pin a `sum`, a `mean` and a `median` past the range of their type (Phase 25, D25.1)

**What changed.** `conformance/laws/dataframe-parity.json` gains eight vectors, each through a `groupBy` and appended
after every earlier vector, which is byte-identical. The evaluator already answered each of them this way.

- **A float `sum` past the float range is refused:** `err-groupby-sum-float-past-greatest` and
  `err-groupby-sum-float-past-least`.
- **A float `mean`, and a `median` over an even count, answer the finite value** where adding the numbers first
  overflows: `groupby-mean-past-range` and `groupby-median-past-range`, over both signs.
- **An int `sum` past the int32 range is refused, and one exactly at either end is answered:**
  `err-groupby-sum-int-past-greatest`, `err-groupby-sum-int-past-least` and `groupby-sum-int-at-each-end`.
- **An int `sum` is held on its final total:** `groupby-sum-int-past-then-back`, whose running total passes an end of
  int32 and returns inside it, answers the exact total.

`transform-laws.json` moves in its version stamp only.

**Class.** Patch: no package behaviour, `api/` row, wire byte or refusal text moves.

**What a consumer does.** A host certifying against `dataframe-parity.json` reproduces the eight new vectors. Where it
answered an infinity or an integer outside int32 for a `sum`, it must refuse. Where it answered an infinity for a
`mean` or a `median` of finite values, it must answer the finite value. Where it checks each partial int `sum` against
int32, or holds the running total at an end, it must add over a wider integer and answer the exact total.
