### `datePart` refuses a part that is not digits, `substr` refuses a split character, and `upper` and `lower` answer from one fixed table (Phase 32, D32.1) — BREAKING, `behaviour`

**`datePart` over text.** The year, the month and the day are read only where every character is an ASCII digit.
Anything else in the part is refused `TypeError`. Before, the part was read as a signed number:

| Text | Part | Before | Now |
|---|---|---|---|
| `2026--5-07` | month | -5 | refused |
| `+026-12-25` | year | 26 | refused |
| `é2026-12-25` | month | -1 | refused |
| `2026- 5-07` | month | 5 | refused |

A text whose part is digits answers as before, and so does a `Date` cell.

**`substr`.** A start or an end that falls between the two halves of a character above U+FFFF is refused `TypeError`,
also where the length asked for is zero. Before, half of the character was answered: `substr('a😀b', 1, 1)`. The bounds
are clamped to the text first, as before, and `substr` and `length` still count UTF-16 units. A text that already holds
half a character is cut as before.

**`upper` and `lower`.** Both answer from the simple case mapping of Unicode 16.0.0, one character to one character, on
.NET and in the JavaScript build. Neither asks the machine. A letter outside the mapping is unchanged.

- *On .NET*, `lower` of `İ` (U+0130) is now `i`, and `upper` of `ı` (U+0131) is now `I`; both were unchanged. The other
  letters that move are ones whose answer already depended on the machine's Unicode data, and they move both ways.
  - On a machine with older data than 16.0, letters that were unchanged are now mapped. With Unicode 15 data, as on the
    Windows machine measured, they are 27 for `upper` (U+019B, U+0264, U+1C8A, U+A7CD, U+A7DB and U+10D70 to U+10D85) and
    27 for `lower` (U+1C89, U+A7CB, U+A7CC, U+A7DA, U+A7DC and U+10D50 to U+10D65).
  - On a machine with newer data, letters that were mapped are now unchanged. With Unicode 17 data, as on the Linux
    machine measured, they are 28 for `upper` (U+A7CF, U+A7D3, U+A7D5 and U+16EBB to U+16ED3) and 28 for `lower`
    (U+A7CE, U+A7D2, U+A7D4 and U+16EA0 to U+16EB8).
  - Where .NET answered from the data it carries itself, `upper` of `ſ` (U+017F) was unchanged and is now `S`.
- *In the JavaScript build*, no letter becomes two, and none is read by its place in the word: `upper` of `straße` is
  `STRAßE` and was `STRASSE`, `ﬁ` stays `ﬁ`, and `lower` of `ΟΔΟΣ` ends in `σ` and ended in `ς`. A letter that only
  a Unicode version after 16.0 maps is unchanged, whatever the engine knows.
- *Speed.* .NET is no slower. In the JavaScript build a text of a dozen characters costs what it did, and a long one
  costs more: about four times as much for a cell of 400 characters.

**The table is published.** `conformance/unicode/case-mapping.json`, with its checksum in `pin.json` beside it, holds
the mapping as pairs of code points. `Fuaran.Compute.Conformance` carries both, so a host can take the table without
building anything.

**The planner.** A filter no longer moves ahead of a `derive` that calls `substr` with literal bounds, nor does a filter
that calls it move ahead of a sort: the call can now fail, and moving a filter past it could hide the refusal.

**The method cards.** `compute.scalar-fn.substr` and `compute.scalar-fn.date-part` state the new refusals under
`TypeError`, with a remedy, and in their rules. They and `compute.scalar-fn.date-trunc` now also say which null answers
null and which is refused; what the evaluator does with a null, and all that `dateTrunc` does, is unchanged. These three
cards are the only ones that move in `conformance/cards/compute-pipeline-cards.json`.

**The vectors.** `conformance/laws/dataframe-parity.json` gains 35 vectors, appended after every earlier one, which is
byte-identical: 16 refusals of `datePart` and 7 of `substr`, each in a vector of its own, and 12 that are answered, six
of them for `upper` and `lower`. `transform-laws.json` moves in its version stamp only.

**The class.** No public signature or wire byte moves, and `api/` is unchanged. What a consumer can observe is a refusal
of a text that was answered, and another letter from `upper` or `lower`: a `behaviour` change. `0.56.1` is tagged, so
the slot opens at `0.57.0`.

**What a consumer does.** Check or repair a date text before `datePart` where its source writes signs, spaces or other
characters in the date. Give `substr` bounds that stand between characters. Where the JavaScript build's `STRASSE` or
word-final `ς` was relied on, make that change after the pipeline. A host that certifies against the vectors takes the
published table and reproduces the 35 new vectors.
