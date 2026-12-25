### A cast of text to int, and `datePart` over text, answer alike on every machine — fix

**What was wrong.** Both reads took the plus and minus signs from the machine's culture settings, so one pipeline
over one table could answer on one machine and be refused on another.

- **Under a culture whose signs carry a direction mark**, such as Arabic (Saudi Arabia, `ar-SA`) or Persian (Iran,
  `fa-IR`), a cast of `-5` or `+5` to int was refused `TypeError`. So was `datePart` over a text whose year, month or
  day slice holds a sign: the month of `2024--5-01`, the year of `-024-05-01`.
- **Under a culture that writes its minus as U+2212**, such as Swedish (`sv-SE`) or Norwegian (`nb-NO`), a cast of
  U+2212 followed by `5` answered `-5`, and `datePart` read the same sign in a slice.

A text of digits alone was read correctly everywhere.

**What it answers now.** Both reads use the invariant rules whatever the machine's settings: the sign is `-` or `+`,
so `-5` answers `-5`, `+5` answers `5`, and a U+2212 minus is refused `TypeError`. The month of `2024--5-01` still
answers `-5`, now on every machine. A machine with neutral settings, or with any culture that writes its signs as `-`
and `+`, sees no change.

**The note beside this one.** [Phase 29's entry](phase-0029.md) and `docs/decisions/D0029.1.md` describe text to int as
read by the invariant rules. That is the rule, and the answer on a machine with neutral settings. It holds on every
machine only from this fix on, and in the JavaScript build only from [Phase 30](phase-0030.md).

**Class.** Patch: no `api/` row, wire byte, refusal text or conformance vector moves. An answer moves only on a machine
whose culture has other signs, and it moves to the one the vectors already state. The `DataFrame.Culture` tests run
both reads under `ar-SA`, `fa-IR` and `sv-SE`.

**What a consumer does.** Nothing is required. A pipeline that relied on a U+2212 minus being read under such a culture
replaces it with `-` before the cast.
