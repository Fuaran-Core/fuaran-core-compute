### The negative binomial's θ stops on a relative rule, its start is moved into the bracket, and the alternation reads θ's change relative to `max(1, θ)` (Phase 653, `D653.1`) — BREAKING, `behaviour`

**What changed.** `Glm.fit` with `GlmFamily.NegativeBinomial None` (and `Fit`'s negative binomial family, which reads
it) solves θ at fixed means under a change below `2⁻²⁰` relative to `|θ| + 2⁻²⁰`, where it read MASS's absolute step
of `2⁻¹³`; moves a moment start that lies outside `[2⁻¹⁹, 2¹⁹]` to the nearer end of that range, where the solver
refused it; and runs its alternation while `|ℓ₀ − ℓ|/d₁ + |Δθ|/max(1, θ) > tol`, where MASS's `d₂` is `1`. θ is
answered to about `1e-9` of its fixed-means root at small θ, where it was `1e-2` at worst; 43 fits of the measured
sweep that were refused (41 at the alternation's cap, as `theta-200-s1` was) are answered, and none that was answered
is refused. Every refusal that remains has a stated cause (`D653.1` item 4).

**The class.** No public surface moves (`api/Fuaran.Compute.Regression.txt` is unchanged). The answers move: θ in its
last digits on most estimated fits, the coefficients and deviance with it where an alternation stops sooner, and a
refusal becomes an answer on the data above. That is a behavioural break, and it rides the draft.

**The vectors.** `conformance/laws/transform-laws.json` moves ONE row, `transform-174-fit-negbin-summary` (θ, its
standard error, the deviance, the null deviance and `r2`; nearer the fifty-digit estimate: θ from 8.5e-10 to
1.4e-11). Every other law file is byte-identical. `fixtures/glm-reference/glm-bits.txt` moves three lines,
`counts-negbin-log` under the tight control and `counts-negbin-sqrt` under the default and tight controls, each named
in `D653.1` with its distance before and after.

**What a consumer must do.** Nothing to compile. A consumer that pinned a negative binomial fit's θ bits re-pins them;
a host that transcribes `Fit` transcribes the three rules.
