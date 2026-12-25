## 0.55.3 — DRAFT

`0.55.2` is tagged, so this slot opens at the next patch for Phase 29: the parity vectors pin what a cast to int,
date or timestamp answers and refuses ([Phase 29](phase-0029.md)). A cast of text to int or to float, and `datePart`
over text, now answer alike in the JavaScript build as on .NET, and the parity vectors pin text to float
([Phase 30](phase-0030.md)). On .NET, text that ends in U+0000 is now refused by all three, where the number before it
was read. The cast to int and `datePart` also answer alike on every machine: on some, the culture settings decided
which signs were read ([the entry](change-text-int-invariant-culture.md)). No package's public surface moves.
