# Fuaran.Core.Compute

A typed dataframe for F# and Fable: a serializable transform algebra with a pure reference
evaluator whose semantics are pinned for cross-host parity, a **certified incremental evaluator**
(a refresh that costs the rows that changed, proved and tested equal to a full evaluation), and a
**columnar op-stream** — table edits as an append-only, hash-chained, replayable, tamper-evident
stream.

FSharp.Core-only and Fable-clean. Apache-2.0.

These packages shipped from the [Fuaran.Core](https://github.com/Fuaran-Core/fuaran-core) repository
through `0.32.0` and were produced here from `0.33.0`, at first under their original ids. **From
`0.36.0` they carry their own: `Fuaran.Compute.*` package ids and the `Fuaran.Compute` namespace**,
and the `Fuaran.Core.*` ids they replaced stop at `0.34.0`, their last published version (no
deprecation package is published; nuget.org keeps that release). A consumer moves its package
references to the new ids and adds `open Fuaran.Compute` beside `open Fuaran.Core`: the module
names inside are unchanged. Why the packages moved is [`DECISIONS.md`](DECISIONS.md) D1; why they
were renamed, and the mapping, is D4.

| Through `0.34.0` | From `0.36.0` |
|---|---|
| `Fuaran.Core.DataFrame` | `Fuaran.Compute.DataFrame` |
| `Fuaran.Core.Column.Ops` | `Fuaran.Compute.ColumnOps` |
| `Fuaran.Core.DataFrame.Conformance` | `Fuaran.Compute.Conformance` |
| (first published under the new id) | `Fuaran.Compute.PipelineQuery` |

## Packages

| Package | What it owns | Built over |
|---|---|---|
| **`Fuaran.Compute.Solvers`** | pinned root finding, one-dimensional minimisation and damped iteration at the bottom of the graph, generic over the caller's functions (`DECISIONS.md` D77): `StoppingRule`, the one value every solver takes (a cap and a test from a closed set: an absolute step, a relative change against a stated floor, a bracket width in units in the last place, a function value of exactly zero), with the answer naming the arm that stopped it and the iteration, and a cap reached answered as `NotConverged`, never as a convergence; `Root.bisect`; `Root.bracketedNewton` (Newton's step from the caller's `f` and `f′`, kept inside a bracket every iteration narrows, the midpoint taken instead when a step leaves the bracket or the last narrowing fell short of the fraction the caller states); `Root.integerSearch` (the smallest integer in a bracket at which a rising function reaches a target); `Minimise.goldenSection`, its two constants written as literals; and `Damped.iterate`, the accept-or-halve loop of an iteratively reweighted fit, given the caller's step, admissibility test, objective and midpoint. Each is `+ − × ÷` and comparisons in one order, with no fused multiply-add and no host mathematics call, so a solver given pinned functions makes the same decisions and answers the same bits on every host; every refusal is named (`RuleInvalid`, `BracketInvalid`, `NotFinite`, `NotConverged`, `StepRefused`, `HalvingExhausted`). `SolversOperations.exactness` classifies every operation and `SolversLaws.laws` is the law family | FSharp.Core only |
| **`Fuaran.Compute.Elementary`** | the scalar pinned mathematics, one step above `Solvers` at the bottom of the graph (`DECISIONS.md` D52, D74): `Elementary.exp`, `ln`, `log10` and the float-exponent `pow`, each answered first by D43's special-value table (`expTable`, `lnTable`, `powTable`, published as data), and `erfc` with the normal distribution, density and quantile (`normalCdf`, `normalDensity`, `normalQuantile`, D58) — each one argument reduction and one polynomial in `+ − × ÷` and comparisons, within one ulp of the true value and byte-identical on every host that transcribes it; the pinned `sin`, `cos`, `sinCos`, `atan` and `atan2` (D84), each behind its own table (`sinTable`, `cosTable`, `atanTable`, `atan2Table`, IEEE 754's quadrant table in full), the argument reduced exactly at every finite double so a large one is answered as accurately as a small one, each form chosen by measurement against a fifty-digit reference and within one unit in the last place over the measured sample (a wider search of each function's worst inputs finds none a whole unit from the true value: D84 item 9); the pinned SplitMix64 generator `Rng` (`ofSeed`, `next`, `uniform53`, `below`, D76), computed in 16-bit limbs so every host draws the same bits; the pinned special functions `Special` (`gammaLn`, `gamma`, `betaLn`, `beta`, `regularizedGammaP`, `regularizedGammaQ`, `regularizedBeta`, `inverseRegularizedBeta`, `polygamma`, `digamma`, `trigamma`, D78, and the incomplete beta function's complement and its inverse, `regularizedBetaComplement` and `inverseRegularizedBetaComplement`, D81), each chosen by measurement against a fifty-digit reference with its accuracy stated by range, and the module where the next special function lands; every operation's exactness class (`ElementaryOperations.exactness`) and `ElementaryLaws.laws`; no fused multiply-add and no host mathematics call | `Solvers` |
| **`Fuaran.Compute.Distributions`** | pinned probability distributions over the special functions (`DECISIONS.md` D79): the cumulative distribution function and the quantile of the standard normal (`Normal.cdf`, `Normal.quantile`, which are `Elementary`'s `normalCdf` and `normalQuantile` under the distribution's name), Student's t (`StudentT.cdf ν x`, `StudentT.quantile ν p`), the chi-square (`ChiSquare.cdf k x`, `ChiSquare.quantile k p`) and Fisher's F (`FisherF.cdf d1 d2 x`, `FisherF.quantile d1 d2 p`), at any degrees of freedom above zero, an integer or not. Each is `+ − × ÷ √`, comparisons and `Elementary`'s pinned functions in one order, so it answers the same bits on every host that transcribes it: the t and the F read the incomplete beta function, its complement and their inverses (D81) and iterate nothing; the chi-square quantile is `Root.bracketedNewton` on the incomplete gamma function under a stated `StoppingRule`. A lower tail keeps its relative accuracy, a quantile is odd about one half bit for bit, and the special-value table is stated on each function (NaN for a parameter that is not above zero and finite and for a probability outside `[0, 1]`; the distribution's bounds at `p = 0` and `p = 1`). The accuracy is measured against a fifty-digit reference and stated by range in D79 and, re-measured to a million degrees of freedom, in D81; it inherits the special functions' own. `DistributionsOperations.exactness` classifies every operation and `DistributionsLaws.laws` is the law family; no fused multiply-add and no host mathematics call | `Solvers`, `Elementary` |
| **`Fuaran.Compute.GeometricAlgebra`** | a pinned conformal geometric algebra, `Cl(4,1)`, whose every convention is recorded before the code (`DECISIONS.md` D85, D86, D87, D88, D89): an opaque immutable `Multivector`, thirty-two coefficients over the null basis `n0 e1 e2 e3 n∞` in one published blade order (`Multivector.init` / `ofScalar` / `basis`, `coefficient` / `toArray` / `grade`); the sum, difference and scalar multiple, one rounded operation for each coefficient; `geometricProduct`, `outerProduct`, `leftContraction` (the one inner product), `scalarProduct` and `squaredNorm`, each one fold from `+0.0` over one table of 1,024 signed terms in one order, a rounded product and then a rounded sum, with no fused multiply-add and no term skipped on a coefficient's value, so every answer is the same bits on .NET, under Fable and in every host that ports it; `reverse`, `gradeInvolution`, `negate`, `dual` and `undual` as copies and exact negation; and the objects of Euclidean space as blades: `Point`, `PointPair`, `Line`, `Circle`, `Plane` and `Sphere`, typed records of their own coefficients, each built from its parameters and `through` its points, with `Blade.join`, `Blade.meet` and the meet within a span, the weights, centres, squared radii and a point pair's two points read back, the `kind` of a blade (a round that is real, tangent or imaginary, a flat, at infinity, zero), and a point's `power` against a sphere and a circle and `signedDistance` from a plane, each as a value and as a `side` under a threshold the caller passes on every call; and the versors: `Rotor`, `Translator`, `Motor`, `Dilator` and `Reflection`, each built from its parameters (an axis and an angle through the pinned `Elementary.sinCos`, a vector, a screw about a line, a centre and a factor through one root, a plane), applied to any object by the sandwich with its reverse, composed by one product, with `exp`, `log` through the pinned `Elementary.atan2` and `interpolate` for rotors and motors, an explicit `normalise`, and a similarity as sixteen doubles in column-major order both ways, a matrix that is no similarity refused by name with the measure that failed. Nothing throws on bad data: a refusal is a case of `GeometryRefusal`, or of `MatrixRefusal` for a matrix. There are no operators, nothing normalises unasked, and a multivector's equality is the float identity. `GeometricAlgebraOperations.exactness` classifies every operation and `GeometricAlgebraLaws.laws` is the law family: the algebra's identities hold bit for bit, or with the two zeros counted equal, on inputs whose arithmetic is exact, and are tested there and not proved; no host mathematics call but the correctly rounded root; and for the nine pairs of operand types the typed functions form most (a rotor with a rotor, a motor with a motor, a translator with a rotor, and a rotor, a translator or a motor applied to a point) the geometric product folds only the terms the two types carry, in the same order and to the same bits (D89; what was measured, and what was not, is under Benchmarks below) | `Fuaran.Compute.Elementary` (and its reference, `Fuaran.Compute.Solvers`) |
| **`Fuaran.Compute.GeometricAlgebraOps`** | geometric transforms as a parametric op algebra over a state of named objects (`DECISIONS.md` D85 item 9, D90): a `GeometricState` generic in the name, whose comparison and spelling the caller supplies (`Naming`), ordered by that comparison; seven `GeometricOp` cases, each carrying parameters and never a coefficient — `Add` an object from its parametric `Form` (a point; two points; a point and a direction; a centre, a radius and a normal; a normal and a distance; a centre and a radius), `Remove`, `Rotate` about an axis through a point, `Translate`, `Scale` about a centre, `Reflect` in a plane and `Screw`; `GeometricOps.apply` and `canApply`, total, the name read first and then the parameters through the algebra's constructor, every refusal named (`GeometricOpRefusal`: an unknown name, a name already present, the constructor's own refusal carried as it gave it, or an object that would hold a NaN) and the state left as it was; `applyAll`, which applies each op in turn and notes each refusal; `invert` (none for `Remove`, and none the state after the op would refuse); `compact`, which answers a run of translations, or of rotations and screws about one axis, as one op, and which nothing else calls; `encode` / `decode`, every float its IEEE-754 bit pattern; and `streamWitness`, so a history rides `Fuaran.Core.OpStream`. Replay builds every object and versor through the algebra's published constructors and applies it by its published `applyTo…`, and normalises nothing. `GeometricAlgebraOpsOperations.exactness` classifies every operation and `GeometricAlgebraOpsLaws.laws` is the law family | `Fuaran.Compute.GeometricAlgebra`, `Fuaran.Core.OpStream`, `Fuaran.Core.Wire` |
| **`Fuaran.Compute.LinearAlgebra`** | a small dense linear-algebra contract in which every operation runs in one pinned floating-point order, so its answers are byte-identical on .NET, under Fable and in every host that ports it (`DECISIONS.md` D49, D50): an opaque immutable column-major `Matrix` (`Matrix.init` / `identity` / `ofColumns` / `column` / `transpose`), vectors as the substrate's `Vector<float>` (a float column is an input without a copy), levels 1 to 3 in module `Blas` (`dot`, `axpy`, `scale`, `add`, `sub`, the scaled `norm2`, `gemv` in column-axpy order, `gemm` in per-element `k` order, `gram`), the checked `UpperTriangular` with `solveUpper` / `solveUpperT`, the one `Givens` rotation, the batch `QR.householder` / `QR.pivoted` with D49's one rank rule, the bit-exact matrix codec `LinAlgWire` (D51), typed `LinAlgError`s, canonical NaN out, every operation's exactness class (`Operations.exactness`), and `LinearAlgebraLaws.laws`; matrix operations only, depending on nothing in Compute (D75); no fused multiply-add on any host | `Fuaran.Core.Column`, `Fuaran.Core.Wire` |
| **`Fuaran.Compute.Regression`** | regression modelling over the matrix operations, every answer byte-identical on .NET, under Fable and in every host that ports it (`DECISIONS.md` D49, D75): least squares by a streaming Givens QR (`QRAccumulator`: O(p²) state, weighted rows, `LeastSquares.ofAccumulator` / `solve` with aliased columns reported), its bit-exact codec `RegressionWire` so a primed fit survives a restart (D51), generalised linear models by IRLS in `Glm` over `Fuaran.Compute.Elementary`'s pinned functions (`Glm.fit`, `Glm.nullDeviance`: Gaussian, Poisson, quasi-Poisson, Gamma, Tweedie, binomial, quasi-binomial, inverse Gaussian and negative binomial families under the identity, log, logit, probit, cloglog, inverse, inverse-square and square-root links, D55, D57, D58), sandwich standard errors HC0 to HC3 (`RobustVariant`, `LeastSquares.robustStandardErrors`, `Glm.robustStandardErrors`, D57), every operation's exactness class (`RegressionOperations.exactness`), and `RegressionLaws.laws`; no fused multiply-add on any host | `LinearAlgebra`, `Elementary`, `Solvers`, `Fuaran.Core.Column`, `Fuaran.Core.Wire` |
| **`Fuaran.Compute.DataFrame`** | the declarative-compute layer: a serializable `Transform` / `ColExpr` algebra (the verb set below), a pure reference evaluator with pinned null, coercion, ordering and float semantics (the cross-host parity contract), a canonical wire codec, the change-relevance `evalFrom`, the typed row delta (`TableDelta`, `Delta.diff`, an associative composition) and the incremental evaluator (`Incremental.plan` / `prime` / `refresh`) | `Regression`, `Distributions`, `Fuaran.Core.Column`, `Fuaran.Core.Wire`, `Fuaran.Core.Unit` |
| **`Fuaran.Compute.ColumnOps`** | the columnar op algebra: a `ColumnOp` union (`SetCell` / `SetColumn` / `InsertColumn` / `RemoveColumn` / `AppendRows` / `ApplyTransform`) with a total `apply` / `canApply`, a partial `invert` (undo/redo), a structural `Diff`, a wire codec and a `StreamWitness` — so table edits ride `Fuaran.Core.OpStream` — plus `deltaOf` and `changedColumns`, the bridges into incremental evaluation | `DataFrame`, `Fuaran.Core.OpStream` |
| **`Fuaran.Compute.PipelineQuery`** | the registered pipeline query: a substrate `Query` declaration paired with the `Transform` pipeline that is its body (`PipelineQuery`), a registry on the substrate's default-deny pattern that admits a pair only when the pipeline's static output schema is closed and IS the declared result schema and its parameter reads agree with the declared parameters both ways and by type (`PipelineQueryRegistry.register` / `enumerate` / `dispatch`, reusing the substrate's `DuplicateQuery` / `NoSuchQuery` and its `Deferred` dispatch), and a canonical wire codec | `DataFrame`, `Fuaran.Core.Query` |
| **`Fuaran.Compute.PipelineTree`** | a pipeline as a substrate tree, edited by the skeleton ops (`DECISIONS.md` D82): `PipelineTree.lift` / `lower`, a lossless round trip between a `Transform list` and a tree whose root is the pipeline and whose nodes are its steps (ids minted from each step's position and content); `PipelineTree.apply` / `applyScript`, an edit through `Ops.apply` under a containment grammar, refused with the tree unchanged when it leaves a step reading a column the static schema walk shows absent there (`PipelineEditRefusal.UnknownColumn`, naming the step); `insertAfter`, the `InsertChild` + `ReorderChildren` batch that places a step mid-pipeline; `streamWitness`, so edits ride `Fuaran.Core.OpStream` and a replay reproduces the tree; `footprint` at the base tree, under which rewrites of different steps are independent; `derive`, the op script between two versions through the substrate's `Diff`; `pipelineHash` (the lowered list's, ids excluded) beside `contentAddress` (ids included); and a canonical wire codec for the tree and its op scripts | `DataFrame`, `Fuaran.Core.Tree`, `Fuaran.Core.Ops`, `Fuaran.Core.OpStream` |
| **`Fuaran.Compute.Conformance`** | the law families over the packages above, beside the substrate's law kit they extend: `transformLaws` (host-evaluator parity against the reference), `aggregateParityLaws`, `columnarOpLaws` / `columnarOpLawsWith`, `incrementalLaws` / `incrementalLawsWith`, `IncrementalDelta.laws` / `lawsWith` / `stateLaws`, `paramLaws`, `schemaWalkLaws`, `nowLaws`, `slotParamLaws` — in module `DataFrameConformance` — and `PipelineQueryConformance.laws` | `DataFrame`, `ColumnOps`, `PipelineQuery`, `Fuaran.Core.Conformance` |

Dependency order, the order of the table and of `pack.ps1`: `Solvers` → `Elementary` → `Distributions` → `GeometricAlgebra` → `GeometricAlgebraOps` → `LinearAlgebra` → `Regression` → `DataFrame` → `ColumnOps` → `PipelineQuery` → `PipelineTree` → `Conformance`. **This table is a derived roster, not a hand-kept list**: the suite holds its rows equal
to the packable projects under `src/`.

## The verb set

A pipeline is a `Transform list`, evaluated left to right over a table. Every value below is data —
it has a canonical wire form, so a pipeline can be stored, diffed, sent and evaluated by another host.

| `Transform` | What it does |
|---|---|
| `Filter of ColExpr` | keep the rows the predicate holds for (a `Having` is a `Filter` after a `GroupBy`) |
| `Project of (string * string) list` | select and rename columns |
| `Derive of string * ColExpr` | add or replace a column computed per row |
| `GroupBy of string list * Agg list` | group and aggregate (`sum`, `mean`, `min`, `max`, `count`, `median`, `stdDev`, `first`, `last`, `countDistinct`; and, over a weight column an `Agg` names, `weightedSum`, `weightedMean`, `weightedVariance`, `effectiveN`) |
| `Join of DataSource * keys * JoinKind` | `Inner`, `Left`, `Right`, `Outer`, `Semi`, `Anti` |
| `Window of WindowSpec` | `RowNumber`, `DenseRank`, `CompetitionRank`, `NTile`, `Lag`, `Lead`, `CumulSum`, `CumulMax`, `CumulMin`, `RollingMean`, `RollingSum`; `Rank` (deprecated: the same computation as `DenseRank`, D24) |
| `Pivot` / `Unpivot` | reshape wide ↔ long |
| `Sort` / `Distinct` / `Limit` | order (keys may be parameter slots), de-duplicate, page |
| `Union` / `Intersect` / `Except` | set operations against another source |
| `Define of FnDef` | a named function the pipeline carries (below); it changes no frame |
| `Fit of FitSpec` | fit a regression per group by the pinned streaming Givens QR (below): coefficients, a summary, fitted values or residuals |
| `Predict of PredictSpec` | score rows against a fitted model (below): the prediction, its standard errors and an interval at any level, its quantile the pinned Student t |
| `KMeans of KMeansSpec` | cluster rows per group from a required seed (below): the assignments, the centres or a summary |
| `Bootstrap of BootstrapSpec` | resample rows per group from a required seed (below): each replicate's aggregates, or a summary with a percentile interval |

| `ColExpr` | |
|---|---|
| `Col`, `Lit`, `Param`, `Now` | a column, a literal cell, a named parameter, the pinned evaluation clock |
| `Binary` | `Add`, `Sub`, `Mul`, `Div`, `Mod`, `Eq`, `Ne`, `Lt`, `Le`, `Gt`, `Ge`, `And`, `Or`, `Contains`, `StartsWith`, `EndsWith` |
| `Not`, `Coalesce`, `Case`, `Cast`, `IsNull`, `InList`, `InParam` | logic, null handling, branching, typing, membership |
| `ApplyFn` | `Abs`, `Round`, `Floor`, `Ceil`, `Sqrt`, `Least`, `Greatest`, `Length`, `Lower`, `Upper`, `Substr`, `Trim`, `Replace`, `Concat`, `IndexOf`, `DatePart`, `DateDiffDays`; `Pow`, `Exp`, `Ln`, `Log10` (below) |
| `Convert` | an explicit unit conversion: the operand under a target `UnitOfMeasure`, refused across dimensions |
| `Quotient`, `Rounded` | an exact (decimal) quotient, and an exact number brought to a stated `Rounding` — a scale slot and a `RoundingMode` |
| `Call`, `Arg` | a call of a function the pipeline defines, and a function body's read of its parameter (below) |
| `Interpolate` | the operand read through a curve given as knots: `Linear`, `Step` or `MonotoneCubic`, clamped or null outside (below) |

**Named functions and curves are data too** (`DECISIONS.md` D48). A pipeline carries its own
functions as `Define` steps — `{ Name; Params; Body }`, the body reading its parameters through `Arg`
and never a column, a parameter optionally defaulting to a literal or a named parameter (a Hill curve
`x^a / (x^a + k^a)` with `a` and `k` bound per evaluation) — and calls them with `Call`. Every call is
**expanded inline before evaluation** (`FnDef.expand`): the definitions are checked once (an unknown
name, a wrong argument count, a recursive call graph and an expansion past §21.8's 512-node expression
bound are each refused by name), and what evaluates is the body, so a call's typing, units, exactness
and incremental behaviour are exactly its body's. `Interpolate` reads an operand through `(x, y)` knots
— strictly increasing, finite, at least two — and is **exact at every knot and byte-identical on every
host**: it is computed from additions, multiplications, divisions and comparisons only, the monotone
cubic under Fritsch and Carlson's slope rule as D48 pins it, monotone wherever its knots are.

**A regression is a step of the pipeline** (`DECISIONS.md` D53). `Fit` names a response column, its
terms as expressions (an interaction is a `Mul`, a polynomial an integer `Pow`, a string or boolean term
one-hot coded against its first level), an intercept, the groups, prior weights, an offset and a ridge
penalty, and the table it answers: `Coefficients` (`term`, `estimate`, `std_error`, `t` and each
coefficient's `unit`, `unit(y) / unit(x)`), `Summary` (`n`, `df`, `sigma`, `r2`, `rank`, the deviances,
the dispersion), `Fitted` or `Residuals`. Ordinary least squares (`Gaussian` under `Identity`) is
evaluated through `Fuaran.Compute.Regression`'s streaming Givens QR, so every estimate and statistic
is **byte-identical on every host**; an aliased column keeps its row with a null estimate; a decimal
response's fitted values, residuals and deviances are decimal. `Poisson` and `Gamma` under `Log` are
fitted by iteratively reweighted least squares over the same kernel and the pinned `exp` and `ln`
(D55), so their coefficients and iteration counts are byte-identical on every host too, and so are `Tweedie(p)`
and quasi-Poisson under `Log` (D57) and, from D58, the general GLM: the binomial and quasi-binomial families
(logistic, probit and complementary log-log regression), inverse Gaussian and the negative binomial (θ fixed or
estimated) beside them, under the whole link set — identity, log, logit, probit, cloglog, inverse, inverse square
and square root — every link through pinned functions (a pinned `erfc` and normal distribution among them); a
separated binomial is refused by name, and a family and link outside the admitted table is refused when the
pipeline decodes. `StdErrors` names
the coefficients' standard errors: classical, or a heteroskedasticity-consistent sandwich HC0 to HC3 (HC3 when a
caller asks for robust errors without naming one), pinned bytes like the rest. Incrementally, a group whose rows were appended continues its stored factorization by
the new rows alone, byte-equal to a full evaluation; an edited group is refitted.

**A fitted model scores rows with its uncertainty attached** (`DECISIONS.md` D56). `Predict` carries a
`Fit` spec and where its model comes from — the training rows, which it fits exactly as `Fit` would, or a
table of the `Coefficients` schema — and appends `predicted` on the link or the response scale (`g⁻¹(η)`
through the link's pinned inverse; on the response scale the standard errors are the delta method's and an
interval's ends are mapped through `g⁻¹`, inside the mean's range, D58). A row is coded as the fit coded its training
rows, a categorical term against the fit's own reference level; a level, a group or a term the model does
not hold is refused by name, and a term in another unit than the fit's is refused rather than mis-scored.
From the training rows it also appends `se_fit` and `se_pred` (`σ̂·√(x₀ᵀ(RᵀR)⁻¹x₀)` and
`σ̂·√(1 + x₀ᵀ(RᵀR)⁻¹x₀)`, one triangular solve against the fit's `R` and a sum of squares) and, at a
declared level, a confidence or prediction interval's `lower` and `upper`, whose quantile is
**`Fuaran.Compute.Distributions`' pinned `StudentT.quantile`** at the residual degrees of freedom (the
normal quantile where the family fixes its dispersion), so any level strictly between zero and one is
admissible (`DECISIONS.md` D79) — and a training row's prediction is its fitted value bit for bit, and
every column is byte-identical on every host.

**A clustering and a resampling replay from a seed** (`DECISIONS.md` D76). `KMeans` and `Bootstrap` draw from
`Rng`, the pinned SplitMix64 of `Fuaran.Compute.Elementary`, and from nothing else, so a pipeline, a seed and the data
answer the same bytes on every host and on every day. The seed is required: a spec has no default, a param slot binds
it per run, and on the wire a literal seed is its digits in a string. Each group, in first-appearance order, draws its
own stream of the seed. `KMeans` names its features as `ColExpr`s, seeds by k-means++ and runs Lloyd's passes in row
order (a tie to the lowest cluster, an empty cluster re-seeded from the farthest row), keeps the best of `Restarts`
seedings, and answers `Assignments` (the input rows with `cluster` appended, clusters numbered from one in seed order),
`Centres` (each centre with its `size` and `withinSS`) or `Summary` (the passes, the total, whether it converged, the
seed, and the silhouette where asked). `Bootstrap` draws as many rows as the group has, with replacement, per
replicate — whole clusters where `Cluster` names a column — computes any `GroupBy` aggregates over the draw, and answers
`Replicates` or `Summary`: the group's own estimate, the replicates' standard deviation, and a percentile interval at
`Level` by one sort-and-interpolate rule. A null feature, a `k` the group cannot fill and a null cluster value are
refused by name. Both steps are planner barriers, and the incremental seam re-evaluates them whole.

**The power functions are exact on every host** (`DECISIONS.md` D43, D54). `Pow` under an integer
exponent runs one pinned routine, binary exponentiation over IEEE-754 multiplication with one
reciprocal for a negative exponent, equal bit for bit to the `x * x * x` a consumer would spell by hand
up to the cube; an `Int` base under a non-negative exponent answers an `Int` and refuses int32 overflow
by name. `Pow` under a float exponent, `Exp`, `Ln` and `Log10` first read a special-value table that
answers every input the hosts' maths libraries disagree on (`pow(0, 0)`, `pow(1, NaN)`, a zero base
under a negative exponent, a negative base under a non-integer exponent, `ln 0`, `exp` overflow and
underflow — a NaN propagates, out of the reals' domain is `Null`, as `Div` by zero is), and every other
input goes to the pinned routines of `Fuaran.Compute.Elementary` (D52): one argument
reduction and one polynomial each, in `+ − × ÷` and comparisons, within one ulp of the true value and
**byte-identical on every host** that transcribes them — never the host's own maths library. So a
pipeline over these functions, and a named function built from them, answers the same bytes everywhere,
and the transform law vectors compare every power column byte for byte. Until Phase 594 these four were
host-rounded within 2 ulp (D43 item 4, superseded by D54). The static walk's `HostRounded` mark
(`SchemaWalk.exactnessOf`) and its decision report (`SchemaWalk.hostRoundedDecisions` — a filter, a key,
a rounding, a cast to int reached by such a value) remain for a value whose lineage the caller declares
host-rounded; no scalar function produces one.

**A 64-bit integer is exact or refused, never a float in silence** (`docs/decisions/D0895.1.md`). Over the
substrate's `int64` column type (`Cell.Int64`), comparison and order are exact against another 64-bit integer, an
`Int` and a `Decimal`, past 2^53 included. `Add`, `Sub`, `Mul`, `Mod`, `Abs`, an integer `Pow`, `Sum`, `CumulSum`
and `RollingSum` answer exact 64-bit integers and refuse a result past the 64-bit range by name, never wrapping;
beside a `Decimal` the arithmetic is the exact decimal's. Beside a `Float`, `Div`, `Sqrt`, `Exp`, `Ln`, `Log10` and
`Interpolate` are refused by name until the pipeline casts. A join or grouping key matches only a 64-bit integer, as
a decimal key matches only a decimal. `Count` stays an `Int`, and arithmetic over two `Int`s still refuses past
32 bits. The frame carries the column boxed, outside the float fast paths, and on the wire the value is its
decimal digits in a string.

## Adoption, in five lines

```fsharp
open Fuaran.Core
open Fuaran.Compute

let pipeline = [ Filter(Binary(Gt, Col "v", Lit(Int 2))); GroupBy([ "g" ], [ { Name = "s"; Fn = Sum; Of = "v" } ]) ]
let full = DataFrame.evalPipeline pipeline table                              // the reference answer
let idw = RowIdentity.byColumn "id"                                             // how a row is keyed
let state = Incremental.primeOn idw pipeline table |> Result.defaultWith (fun e -> failwithf "%A" e)
let next = Incremental.refreshOn idw pipeline state (Delta.diff idw table table' |> Result.defaultValue FullRefresh) table'
```

`Incremental.result next` equals `DataFrame.evalPipeline pipeline table'` for every delta, whichever
internal path ran — that equality is the contract; the saving is the implementation detail.
`Incremental.plan pipeline` says, before anything runs, whether a refresh will be restricted.
[`docs/incremental-evaluation.md`](docs/incremental-evaluation.md) is the full on-ramp.

A state outlives its process through `IncrementalCodec.encode` / `decode` (a canonical wire string,
keyed by the pipeline's hash and the source's fingerprint; a refresh from the decoded state equals a
refresh from the original). Read the measurement in the on-ramp before storing one: on a cheap
pipeline, reading the state back costs more than the evaluation it saves.

A consumer that evaluates many pipelines over one source — a sheet, a dashboard — prepares the
source once and pays the `Table` boundary once (`0.34.0`):

```fsharp
let prepared = DataFrame.prepare table                                          // one typed unpack per column
let a = DataFrame.evalPrepared DataFrame.noResolve Map.empty pipelineA prepared // = DataFrame.evalPipeline pipelineA table
let b = DataFrame.evalPrepared DataFrame.noResolve Map.empty pipelineB prepared
let state = Incremental.primeOnPrepared idw pipelineA prepared                  // = Incremental.primeOn idw pipelineA table
```

`Prepared` is opaque; `evalPrepared` takes the resolver, env and pipeline exactly as
`DataFrame.evalPipelineWithInEnv` does, and answers the same cells and the same errors.

A consumer that feeds one pipeline's answer to the next — a sheet's nodes, chained dashboard
bindings — keeps each answer prepared with `DataFrame.evalToPrepared` (`0.38.1`), so the chain pays
the boundary once in and once out rather than at every hop:

```fsharp
let first = DataFrame.evalToPrepared DataFrame.noResolve Map.empty pipelineA prepared // Result<Prepared, EvalError>
let last = first |> Result.bind (DataFrame.evalPrepared DataFrame.noResolve Map.empty pipelineB)
let table = first |> Result.map DataFrame.toTable // built on demand; = the evalPrepared answer
```

`evalToPrepared` refuses exactly when `evalPrepared` does, and `toTable` of its answer is
`evalPrepared`'s table. Three pipelines over 100,000 rows, chained this way, take 0.38 of the
Table-chained time on .NET and 0.58 under node.

## Writing expressions by hand: `Fuaran.Compute.Syntax`

`open Fuaran.Compute.Syntax` (`0.44.0`, Phase 626, `DECISIONS.md` D67) brings short helpers for hand-written
`ColExpr`. Each builds exactly the node its constructor builds, so nothing a consumer that does not open the module
can observe changes: the wire bytes, the evaluator and the planner see the same tree.

```fsharp
open Fuaran.Compute.Syntax

// Filter(Binary(Gt, Col "salary", Lit(Int 95)))
let rich = Filter(col "salary" .> litInt 95)

// Filter(Binary(And, Binary(Eq, Col "dept", Param "dept"), Not(IsNull(Col "bonus"))))
let chosen = Filter(and' (col "dept" .= param "dept") (not' (isNull' (col "bonus"))))
```

The arithmetic and comparison operators are the F# operators behind a leading `.` (`.+ .- .* ./ .% .= .<> .< .<= .>
.>=`) and bind as those operators do. `And` and `Or` are the functions `and'` and `or'`, not operators: F# reads
`.&&` and `.||` at the comparison level, so `a .> b .&& c .< d` would build a different, well-typed tree. A helper
whose plain name FSharp.Core already binds takes a trailing prime (`not'`, `isNull'`), and a literal names its cell
case (`litInt`, `litStr`, `litNull`), so opening the module shadows nothing.

## What incremental evaluation costs — measured, and where full evaluation wins

The incremental evaluator is **certified**: its agreement with the reference evaluator is a
generated law family (`IncrementalDelta.laws`) run over every step class, and the pipeline evaluator's
cost model is an F\* theorem (see [Proofs](#proofs)). What it is **not** is always faster, and the
measurements say where:

- **A pipeline that shrinks the table wins.** 20,000 rows, one row edited, one comparison per row:
  `Filter > GroupBy` refreshes in 13.0 ms against a 26.3 ms full evaluation (2.0×);
  `Filter > Sort > Limit 10` in 25.8 ms against 55.7 ms (2.2×); `Filter > GroupBy > Filter` in
  10.4 ms against 16.7 ms (1.6×). The suite's `Scaling` family asserts all three.
- **A refresh on every corpus node the seam accepts is held no dearer than the full evaluation it
  replaces**, plus a fixed per-call floor: the clock leg times the refresh alone against the
  one-thread full evaluation, the one-row edit and the one-row append at 1,000, 20,000 and 100,000
  rows. Since Phase 448 a refresh assembles its result from the prior one, and since Phase 451 its
  per-row caches are chunked; on one Arm64 leg every cell read at most 0.85 of its full evaluation
  (the 20,000-row append on `lines`: 0.128 ms against 0.528 ms). The two nodes the seam declines,
  `inner join` and `pivot`, refresh by the full evaluation, and `plan` names why. The figures are in
  [`docs/performance.md`](docs/performance.md).
- **The floor is one pass over the new source.** A refresh is handed the whole table and must read
  it to know what moved; what scales with the delta is everything else, and
  `IncrementalRefreshCostTests` counts that, clock-free.

So: `plan` tells you whether a refresh will be restricted, never whether it will be faster for your
pipeline. The bound holds on the corpus, on the machines recorded; measure your own shapes.

## Composing with `Propagation` — an edit, one refreshed row, a column-granular dirty set

`ColumnOps` is the bridge between a table edit and the two evaluators downstream of it. Worked once,
over an `orders` table of 1,000 rows keyed by `id` and a `lines` pipeline that derives
`amount = qty * price`:

```fsharp
open Fuaran.Core

let rid = RowIdentity.byColumn "id"
let op = SetCell("price", row, newPrice)                        // one cell of the 1,000-row table
let orders' = ColumnOps.apply op orders |> Result.defaultWith (failwithf "%A")

// The row half: deltaOf names the ONE row the edit moved, so the refresh evaluates one row.
let delta = ColumnOps.deltaOf rid orders op                     // RowSet [ ByKey …, RowChanged ]
let next = Incremental.refresh DataFrame.noResolve Map.empty rid lines state delta orders'
// (Incremental.footprint next).Recompute = RowsRecomputed 1

// The column half: changedColumns is the changed-parts function Propagation reads.
let dirty =
    Propagation.dirtyFromChangedParts partDeps (fun _ -> ColumnOps.changedColumns op) (Set.singleton "orders")
// every node reading `price`, and everything downstream of it — not a node that reads only `id`
```

- **One row, where a column invalidation is every row.** The same edit handed to the refresh as a
  column change (`Delta.ofChange rid.Scheme (ColumnOps.changeOf op)`) re-evaluates all 1,000 rows.
  `deltaOf` is one row for a cell edit, the rows whose cell moved for a column edit, the removed and
  added keys for a key edit, and `FullRefresh` wherever the op or the row identity cannot say more (a
  schema change, a whole-table transform, an append reusing a key or carrying none).
- **Only the first hop narrows.** `changedColumns` is `None` for an append, which moves every column,
  and the dirty set then degrades to the node-level one. A node that reads a recomputed node is always
  dirty: which of its columns moved is not known until it is recomputed.
- **The sheet.** The `PropagationComposition` suite composes both halves: a source edited through
  `ColumnOps`, a formula tree edited by `UpdateNode`, driven by `Propagation.evalFromWith` with each
  table node's incremental state carried as its prior, and certified by the substrate's
  `Conformance.propagationPriorLawsAt` — including two evaluators the family must refuse, one
  that trusts a stale prior and one whose prior-blind reading drifts from the reference. The sheet
  is Phase 250's, carried here from the Fuaran.Core suite by Phase 261. `Propagation`, `Ops` and
  `Tree` are test references of that suite only; no package here takes them.

Whether the one-row refresh beats a full evaluation is the question the section above answers by
pipeline shape — for a row-preserving node like `lines`, measure first
([`docs/incremental-evaluation.md`](docs/incremental-evaluation.md), Phase 250).

## Editing a pipeline as a tree: `Fuaran.Compute.PipelineTree`

A pipeline is an ordered `Transform list`, and its hash says that two pipelines differ, never how.
`PipelineTree.lift` turns it into a substrate tree, so a change to it is a recorded, validated,
replayable op, the edit model every tree domain has:

```fsharp
let context = PipelineContext.ofSchema schema          // what the edits are checked against
let v1 = PipelineTree.lift pipeline
let step = PipelineTree.step (PipelineTree.freshId v1) (Filter(Binary(Gt, Col "x", Lit(Float 0.0))))
let edit = PipelineTree.insertAfter v1 (Some v1.Children[0].Id) step

match PipelineTree.apply context edit v1 with
| Ok v2 -> PipelineTree.lower v2                       // the Transform list the evaluator runs
| Error(PipelineEditRefusal.UnknownColumn(stepId, column, _)) -> failwithf "%s reads %s" stepId column
| Error refusal -> failwithf "%A" refusal
```

The pipeline hash stays the lowered list's (`PipelineTree.pipelineHash`), so one pipeline reached by
two edit histories has one identity; the tree's `contentAddress` includes the step ids. An applied
edit is the record of a version; `PipelineTree.derive v1 v2` answers a script for two versions that
carry none, and two lifts of unrelated lists derive the honest worst case, every step replaced.

## How it sits on the substrate

The compute strand stands on four `Fuaran.Core` packages and on nothing above them:
`Fuaran.Core.Column` (the typed, null-aware columnar `Table` and its canonical codec) and
`Fuaran.Core.Wire` (the canonical JSON) are what the dataframe is built over;
`Fuaran.Core.OpStream` records columnar edits; `Fuaran.Core.Conformance` is the law kit the
dataframe families extend. All four are taken **by package**, at one pin (`FuaranCoreVersion` in [`Directory.Packages.props`](Directory.Packages.props)),
and the `Compute boundary` tests refuse a fifth — or any reference that is not a public package.

Two projects take more, each a designed widening the boundary tests hold for that project alone:
`Fuaran.Compute.PipelineQuery` takes `Fuaran.Core.Query` (Phase 281), and `Fuaran.Compute.PipelineTree`
takes `Fuaran.Core.Tree` and `Fuaran.Core.Ops` (Phase 603).

## The law kit

`Fuaran.Core.Conformance` is a property-based law kit a domain runs against its own witness; this
repository's `Fuaran.Compute.Conformance` adds the families over the dataframe layer, reading
the kit's `ConfRng`, `LawResult`, `StreamGen` and adequacy guard and nothing private of it. A host
with its own dataframe evaluator certifies against `transformLaws`, and a host that cannot link this
package reads the same reference answers from
[`conformance/laws/transform-laws.json`](conformance/laws/transform-laws.json) — emitted here,
stamped with this repository's version, and carried as a declared copy in the shared wire-format
corpus.

## The pipeline wire specification, and the pipeline hash

A pipeline's bytes are a published format: the
[pipeline wire specification](https://github.com/Fuaran-Core/fuaran-pipeline-specification) states the canonical
encoding of every `Transform` and `ColExpr` case, and the minting rule `compute-pipeline-sha256-v1`, which
`Pipeline.hash` implements:

```fsharp
Pipeline.hash [ Distinct ]   // Ok "sha256:a82d75f66b759246871af23ec87fbb425d2c136f262ecc7e601d7b61c0424436"
Pipeline.hashAlgorithm       // "compute-pipeline-sha256-v1" - carry it beside the value
```

A pipeline with no canonical bytes (a NaN or infinite literal, an ill-formed string) has no hash: `Pipeline.hash`
answers `Error`, never a digest of a substitute.

**The specification's corpus is a build input of this repository.** The suite certifies against it, and fails when it
is absent. Clone it beside this repository's main working tree, under the directory name the suite looks for:

```powershell
git clone https://github.com/Fuaran-Core/fuaran-pipeline-specification ../Fuaran-Pipeline-Specification
```

or point `FUARAN_PIPELINE_SPEC` at a checkout. **Forward coupling** (`DECISIONS.md` D83): a new `Transform` or
`ColExpr` case, a new registry token, or a change to any member, ordering or encoding lands in one change-set across
this codec and the specification's text, schema, corpus and `manifest.json`. The corpus is generated here,

```powershell
dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-pipeline-corpus ../Fuaran-Pipeline-Specification
```

and the suite holds the specification's committed corpus to that emission, so a case added here alone fails the build.

## Building and testing

Requirements: the .NET SDK pinned in [`global.json`](global.json).

```powershell
./run.ps1            # restore tools, format, sweep, build, test
./verify.ps1         # format-check + publication sweep + build + tests (the gate)
./verify.ps1 -Proofs # ... and the F* proof leg (downloads the pinned prover once)
./pack.ps1           # the twelve packages into a local folder feed
```

The substrate packages restore from nuget.org; `nuget.config` also names a local folder feed so a
maintainer's fresh pack of the substrate shadows the released package at the same version.

## Benchmarks

`benchmarks/Fuaran.Core.Compute.Benchmarks` is a BenchmarkDotNet harness over a fixed corpus: a
spreadsheet-shaped sheet (two nodes over an `orders` table, each beside a hand-written
arrays-and-loops arm that is the yardstick), the three `Scaling` pipelines, and a join, a
high-cardinality group-by, a pivot, a window and a two-key sort. Allocations are measured on every
benchmark. The verify gate builds it and never runs it; run it by hand, in Release:

```powershell
dotnet run -c Release --project benchmarks/Fuaran.Core.Compute.Benchmarks -- --check        # assert the corpus, time nothing
dotnet run -c Release --project benchmarks/Fuaran.Core.Compute.Benchmarks -- --filter '*'   # every benchmark
dotnet run -c Release --project benchmarks/Fuaran.Core.Compute.Benchmarks -- --filter '*Sheet*'
dotnet run -c Release --project benchmarks/Fuaran.Core.Compute.Benchmarks -- --filter '*Layer6*'  # the host kernels, portable against native
```

The harness refuses to run when its process architecture is not the machine's, for example the x64
`dotnet` on an Arm64 machine: an emulated JIT is not a valid instrument for the kernels. The `Layer6`
morsel suite records the compiled `Kernels.MorselRows`. To sweep it, rebuild with the constant
changed, run `--filter '*Layer6.Morsels*'`, and restore it.

The node leg times the same corpus through the Fable-compiled sources. It needs `node` and a Fable
toolchain, which this repository does not carry: point `-FableFrom` at a directory whose dotnet tool
manifest provides `fable`.

```powershell
pwsh benchmarks/Fuaran.Core.Compute.Benchmarks/Node/run-node.ps1 -FableFrom <dir> [-Runs 10]
```

Recorded runs are under [`benchmarks/results/`](benchmarks/results/), one file per date and machine.

The geometric algebra's specialised products (Phase 730, `DECISIONS.md` D89) were measured on one laptop, on .NET and
under node, three runs a host, and every figure is in
[`benchmarks/results/2026-11-24-i7-8650u-phase-730.md`](benchmarks/results/2026-11-24-i7-8650u-phase-730.md),
computed from the committed captures by the script beside it. All nine pairs were kept by the margin D89 stated
before measuring; one of them falls below that margin on .NET when every committed run is pooled, and D89 says so.
The six typed functions measured that use them ran 6.3 to 8.7 times faster on .NET and 6.7 to 11.7 times under node.
A function that uses none of them, `Motor.applyToSphere`, measured slower on .NET in five of seven runs of the final
tree (9.4 to 12.0 µs against 4.3 to 5.3 µs in seven runs of the base). A later measurement found the cause in the
machine and not the tree: on that laptop the product runs at about half speed when its thread shares a physical core
with another busy thread, on both trees alike (D89 item 9). Not
measured: another machine or runtime, allocation, a cold start, or any host the answers are transcribed to.

## Proofs

`proofs/ColumnOps.fst` models the columnar op algebra — `apply` / `canApply` / `invert` /
`Diff.toOps` over a table with a validity mask, with totality, all-or-nothing rejection, the dry
run's agreement, well-formedness preservation and `invert`'s round trip proved.
`proofs/Pipeline.fst` models the counted pipeline driver and its expression evaluator — totality,
budget monotonicity, and the evaluator's work bounded by the expression's size. Each model is
checked by a pinned F\* release and extracted to F#; the committed extraction under `proofs/oracle/`
is held to a fresh one, and the `Proofs.Oracle` family runs it beside production. The leg's scripts
under `proofs/kit/` are adopted by copy from the Fuaran.Core repository and declared in
[`copies.json`](copies.json).

## Releases

A `v*` tag runs [`.github/workflows/publish-packages.yml`](.github/workflows/publish-packages.yml),
which runs the gate in Release, packs every packable project under `src/` (the twelve in the table above)
with its snupkg of symbols, and pushes them to nuget.org under **Trusted Publishing** — an OIDC exchange, no
API key.
**The nuget.org trusted-publishing policy for THIS repository
(`Fuaran-Core/fuaran-core-compute`, workflow `publish-packages.yml`) must be registered by the package
owner before the first tag**; until it is, the run fails at the `NuGet/login` step. That failure
reads like an authentication problem and is the missing registration. A branch push publishes
nothing. [`docs/releases/`](docs/releases/README.md) records each version's changes by class, a file per change,
against the contract in [`STABILITY.md`](STABILITY.md).

## Decisions

Why the packages are as they are is recorded in two places. [`DECISIONS.md`](DECISIONS.md) holds D1 to D91,
cited `D<n>` throughout this README and the sources, and is closed. Every decision since is a file of its own
under [`docs/decisions/`](docs/decisions/), named for the phase that made it and cited `D<phase>.<n>`
(`D735.1`, the layout).

## License

Apache-2.0 — see [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE).
