### `Cast` reads an instant's UTC calendar day, and `ScalarFn.DateTrunc` truncates a date or an instant to a year, a quarter, a month, a week or a day (Phase 866) — BREAKING, `union-widening` + `behaviour`

**What changed.**

- **`Cast(DateType, _)` over a `Timestamp`.** The cast answers the UTC calendar day that contains the instant,
  for every resolution: the epoch second divided by a day's seconds, rounded toward negative infinity, so
  `1969-12-31T23:59:59Z` is `1969-12-31`. No zone or offset is applied, and a null is null. Before, the cast refused
  every timestamp (`TypeError "cannot cast to date"`). A text that is no canonical instant is refused by name.
- **`ScalarFn.DateTrunc`, wire token `dateTrunc`.** `ApplyFn(DateTrunc, [unit; expr])` answers a `Date`: the first
  day of the unit containing `expr`'s day. `unit` is `"year"`, `"quarter"`, `"month"`, `"week"` (the Monday on or
  before the day) or `"day"`, compared byte for byte; `expr` is a `Date`, or a `Timestamp` read by the cast's rule.
  A null `expr` is `Null` whatever the unit. Any other unit, a null or non-string unit beside a present `expr`, and an
  `expr` that is neither a date nor an instant are refused `TypeError`. The week of `0000-01-01` and `0000-01-02`
  begins in the year `-1`, which no date holds, and is refused `OverflowError` (`docs/decisions/D0866.1.md`).
- **Typing and the planner.** A truncation is typed a date column, null exactly where `expr` is, and states no
  unit. `Plan.isTotal` admits a cast of a timestamp to a date, and a truncation whose unit is the literal `"year"`,
  `"quarter"`, `"month"` or `"day"` over a date or a timestamp; `"week"` is not admitted, because it can refuse.
- **The compiled path.** A truncation of a date column reads and writes the day count, as `DatePart` reads it,
  through the reference arm's own function, so its answers and its refusals are the reference arm's word for word.

**The class.** `ScalarFn` is a closed, published union and gains a case, so the `Public surface` family reads
`api/Fuaran.Compute.DataFrame.txt` as `union-widening`: a consumer that matches over `ScalarFn` exhaustively must
add the case. The wire surface is additive (one document per wire-bearing package: `api/wire/Fuaran.Compute.DataFrame.txt`,
`Fuaran.Compute.ColumnOps.txt` and `Fuaran.Compute.PipelineQuery.txt`). The cast's change is behaviour: a pipeline
`0.51.0` refused now answers. The slot is already a breaking minor (Phase 780), so the version does not move.

**The specification.** The pipeline wire specification's D11 states both meanings. Its corpus gains
`token/scalarfn-date-trunc.json` and that vector's manifest entry, regenerated from this repository's emission in the
same change-set; no other vector moves.

**What a consumer must do.** A match over `ScalarFn` adds `DateTrunc`. A port of the evaluator reads an instant's day
as stated above, and truncates over the integer day count; a week is the Monday on or before.
