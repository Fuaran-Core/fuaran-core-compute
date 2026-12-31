## 0.60.0 — DRAFT

`0.59.0` is tagged, and this slot opens at the next minor because Phase 827 refuses pipelines that `0.59.0` answered: an
exact decimal of more than 4096 digits is refused, as an operand and as an answer ([Phase 827](phase-0827.md)). This is a
change of behaviour; no package's public surface moves.

The decimal casts are also held at both ends of the 64-bit range, with no answer changed ([Phase 826](phase-0826.md)).
