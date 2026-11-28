### The clock leg judges a declined shape by what it did, and every ratio in interleaved pairs (Phase 605, `D605.1`) — none, no package surface moves

**What changed.** The test suite's clock leg, and nothing a consumer runs. A declined tick is a diff and a
reference evaluation, so the leg's old check, which timed it against a diff and a reference evaluation plus a
per-call floor under 1% of them, compared two timings of one piece of work and went red under ordinary load.
What a declined tick does is now counted in the main suite: the plan's reason, no row keyed by the refresh,
and one diff and one reference evaluation's allocation. On the clock it is held to 1.1 times its diff and
reference evaluation, the spread of that same-work comparison, plus the floor. Every ratio the leg judges
(tick or refresh against the full evaluation, a declined tick against its fall-back) is now the median of
per-round ratios from interleaved samples, with the full evaluation's best figure the one each bound
multiplies, so no bound moved and `tickBound` is unchanged. The decision is
[`D605.1`](../../decisions/D0605.1.md); the measurements are in `docs/incremental-evaluation.md`, "The clock
leg reads red only for a regression".

**For a consumer, nothing.** No source, signature or wire byte moves, and every baseline under `api/` is
unchanged.
