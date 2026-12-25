### The parity vectors pin what dateDiffDays and datePart read from text (Phase 31, D31.1)

**What changed.** `conformance/laws/dataframe-parity.json` gains 100 vectors, each one call in a `derive`, appended
after every earlier vector, which is byte-identical. Twenty-five are answered (`derive-date-diff-days-…`,
`derive-date-part-…`) and 75 are refused, each refusal in a vector of its own (`err-derive-date-diff-days-…`,
`err-derive-date-part-…`). The evaluator already answered each of them this way.

- **`dateDiffDays`, answered.** The second day less the first, for every pairing of a date, a timestamp and a string,
  and for a timestamp of each finer unit. A null on either side answers null. An instant counts as its day, whatever
  its time. 29 February counts in 2024 and in 2000, and is absent from 2023 and 1900. The days run from `0000-01-01`
  to `9999-12-31`, and across 1970 in both directions.
- **`dateDiffDays`, text longer than a day.** Read by its first ten characters, whatever follows them.
- **`dateDiffDays`, refused.** A day that does not exist: 31 February, 30 February in a leap year, 29 February in a
  common year, 31 April, month 0 or 13, day 0 or 32. A sign or a space in the place of a digit. Text shorter than ten
  characters, or with another separator than `-`. A digit that is not ASCII. Eleven of the faults are refused on each
  side of the call, the others as the first operand.
- **`datePart` over text outside ASCII.** The year is characters 0 to 3, the month 5 and 6, the day 8 and 9, counted
  in UTF-16 units: `é` and `€` are one each and `😀` is two. So `202é-12-25` answers month 12 and day 25, and
  `20😀-12-25` does too. The part is refused where a character of it is no digit, or where the text ends before it does.

`transform-laws.json` moves in its version stamp only.

**Class.** Patch: no package behaviour, `api/` row, wire byte or refusal text moves.

**What a consumer does.** A host certifying against `dataframe-parity.json` reproduces the 100 new vectors: it must
answer, or refuse, each call as they have it. A host whose date constructor carries 31 February into March must refuse
that day. One whose integer parser takes a sign or a space must refuse `+026-01-01` and `2026- 1-01`. One whose text is
bytes or code points must find the part `datePart` reads by counting UTF-16 units.
