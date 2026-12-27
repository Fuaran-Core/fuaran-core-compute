### The parity vectors pin the order of text (Phase 33, D33.1)

Text is ordered by UTF-16 unit, with no locale.

**What changed.** `conformance/laws/dataframe-parity.json` gains fourteen vectors, appended after every earlier vector,
which is byte-identical. The evaluator already answered each of them this way, on .NET and in the JavaScript build.

- **`sort`:** `sort-text-asc` and `sort-text-desc` over seventeen texts, and `sort-text-second-key` with the text as the
  second of two keys.
- **The six comparisons**, each over the same twenty pairs: `derive-text-eq`, `-ne`, `-lt`, `-le`, `-gt` and `-ge`.
- **A comparison with a literal:** `filter-text-lt-literal`.
- **`min` and `max`:** `groupby-text-min-max` over every row, and `groupby-text-min-max-by-key` with a group for each
  case below.
- **A group key, sorted after the grouping:** `groupby-text-key-then-sort`.
- **`rank`:** `window-text-rank`.

The texts set a character above U+FFFF against one from U+E000 to U+FFFF, alone and after a shared prefix, against one
below U+E000, and against another above U+FFFF. They hold a text that is a prefix of another, the empty text, and upper
against lower case. The order by UTF-16 unit and the order by code point part in the first of these only: `😀` (U+1F600)
comes before `Ａ` (U+FF21).

`transform-laws.json` moves in its version stamp only.

**Class.** Patch: no package behaviour, `api/` row, wire byte or refusal text moves.

**What a consumer does.** A host certifying against `dataframe-parity.json` reproduces the fourteen new vectors: it must
order text by UTF-16 unit in `sort`, in a comparison, in `min` and `max`, and in `rank`. One whose text is bytes or code
points must compare the UTF-16 units, and none may ask its platform's locale.
