### `Root.bracketedNewton` refuses a start outside the bracket, and a `shrink` that is no fraction, before it answers a zero at an end (Phase 654, `D654.1`) — none, `behaviour`

No signature moves, so this change RIDES `0.48.0`: every baseline under `api/` and `api/wire/` is unchanged.

**What changed.** `Root.bracketedNewton` of `Fuaran.Compute.Solvers` read the function at both ends and answered an
end whose value was exactly zero (`ExactZero`, zero iterations) before it looked at the start or at `shrink`, so a
start outside the bracket, or a `shrink` outside `(0, 1]`, was answered with that end. It reads its arguments first:
the rule, the ends, the values at them, `shrink`, then the start strictly inside, and only then a zero at an end.
A zero at an end with valid arguments is still answered at once, as `Root.bisect` answers it. The decision and what
was considered is [`D654.1`](../../decisions/D0654.1.md).

**What answers other bits.** A call whose start is not strictly inside the bracket, or whose `shrink` is not in
`(0, 1]`, and where the function is exactly zero at an end: it was the end, it is now `BracketInvalid` or
`RuleInvalid`. Every call with valid arguments answers the bits it answered, and so does every call of
`Glm`, `ChiSquare.quantile` and `Special`'s inverses: every law file but `solvers-laws.json` is byte-identical, and
that one gains four vectors (`newton-start-outside-a-root-end-refused`, `newton-start-at-a-root-end-refused`,
`newton-start-outside-a-high-root-end-refused`, `newton-shrink-zero-at-a-root-end-refused`) and moves none.

**For a consumer.** Nothing to change. A caller to whom a bracket end is no estimate (`Glm`'s θ) still tests the
answer for one; the solver does not refuse it.
