### The parity vectors pin what a cast to int, date or timestamp answers and refuses (Phase 29, D29.1)

**What changed.** `conformance/laws/dataframe-parity.json` gains 43 vectors, each one `cast` in a `derive`, appended
after every earlier vector, which is byte-identical. Twelve are answered and 31 are refused, each refusal in a vector
of its own (`err-derive-cast-…`). The evaluator already answered each of them this way.

- **Float to int.** Truncated toward zero, and answered at both ends of int32. Refused where the float is past an end
  before truncation (`2147483647.5` is), and where it is NaN or an infinity.
- **Decimal to int.** Truncated toward zero first, then held to int32: `2147483647.5` answers `2147483647`, and
  `2147483648` is refused.
- **Text to int.** Read by the invariant rules: an optional sign and ASCII digits, with spaces, tabs or newlines
  around them. Leading zeros and `-0` are answered. Refused: a number past either end, a digit separator, a decimal
  point, an exponent, the empty text, a sign alone, a space after the sign, a no-break space, and a digit that is not
  ASCII.
- **Text to date.** A calendar day written `YYYY-MM-DD` and nothing else: a day the month does not have, an unpadded
  month, a trailing space and a full instant are refused.
- **Text to timestamp.** For each of the four units, an instant with a `T` and a `Z`, at the unit's own resolution or
  with no fraction. A fraction finer than the unit is refused, as are a space for the `T` and an offset for the `Z`.
- **Timestamp to date.** The UTC calendar day, for each unit: the last moment before 1970 is `1969-12-31`.

`transform-laws.json` moves in its version stamp only.

**Class.** Patch: no package behaviour, `api/` row, wire byte or refusal text moves.

**What a consumer does.** A host certifying against `dataframe-parity.json` reproduces the 43 new vectors: it must
refuse, or answer, each cast as they have it. A host that reads text with a more permissive integer, date or instant
parser must refuse what the reference refuses. One that wraps or saturates a number outside int32 must refuse it. One
that truncates an instant toward zero when it takes the day must take the UTC day before 1970 as well.
