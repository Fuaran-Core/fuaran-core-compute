## 0.56.0 — released 2026-12-25 as `v0.56.0`

`0.55.2` is tagged, and this slot stands at the next minor because Phase 30 refuses text that `0.55.2` accepted: text
that ends in U+0000 is no longer read as the number before it, by a cast to int, by a cast to float or by `datePart`
([Phase 30](phase-0030.md)). That is a change of behaviour; no package's public surface moves.

The same phase makes those three reads answer alike in the JavaScript build as on .NET, and pins text to float in the
parity vectors. The vectors also pin what a cast to int, date or timestamp answers and refuses
([Phase 29](phase-0029.md)). The cast to int and `datePart` answer alike on every machine too: on some, the culture
settings decided which signs were read ([the entry](change-text-int-invariant-culture.md)).
