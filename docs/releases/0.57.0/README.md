## 0.57.0 — released 2026-12-26 as `v0.57.0`

`0.56.1` is tagged, and this slot stands at the next minor because Phase 32 refuses text that `0.56.1` answered:
`datePart` refuses a year, month or day that is not all digits, and `substr` refuses a cut through the middle of a
character. `upper` and `lower` answer from one fixed table of Unicode 16.0's case mapping, whatever the machine, which
moves a few letters ([Phase 32](phase-0032.md)). These are changes of behaviour; no package's public surface moves.
