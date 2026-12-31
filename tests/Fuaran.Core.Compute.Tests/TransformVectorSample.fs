namespace Fuaran.Compute.Tests

// ============================================================================
//  The declared sample the transform law vectors are drawn from (Phase 342:
//  split out of `LawVectorExport` unchanged, so that a host other than .NET can
//  REPRODUCE the sample rather than read the committed file). FSharp.Core, the
//  dataframe package and the conformance kit's `ConfRng` only, and Fable-clean:
//  the node benchmark harness compiles this file and runs the prepared-result
//  law over the same `(source, pipeline)` pairs the committed
//  `conformance/laws/transform-laws.json` records. `LawVectorExport` renders the
//  file from this module; `LawVectorTests` holds the committed file equal to
//  that render, so the two cannot describe different samples.
// ============================================================================

module TransformVectorSample =

    open Fuaran.Core
    open Fuaran.Compute

    /// The seed and sample size the exported vectors are drawn from. Declared rather than taken
    /// from a test's own law invocation, because a host re-running the family must be able to
    /// reproduce the sample from the file alone.
    let seed = 20260904

    /// Two draws of each of the eight pipeline shapes below, then one of each decimal shape (Phase
    /// 277). Far fewer than a law run: each vector carries three whole wire strings, and a host does
    /// not need a hundred draws of the same eight shapes to disagree with the reference.
    let private baseIterations = 16

    // -----------------------------------------------------------------------
    //  the declared sample generator
    // -----------------------------------------------------------------------

    /// The eight pipeline shapes, chosen to reach the semantics the parity contract pins rather
    /// than to be numerous: null propagation through a predicate, sort/distinct stability over a
    /// tie-heavy key, int↔float coercion, group stability and aggregate null handling, an
    /// offset window, the pinned division-by-zero answer, the canonical float layout on a
    /// non-terminating quotient, and a pipeline the reference REFUSES — which is a parity case in
    /// its own right, since the law requires the host to refuse it too.
    let private baseShapeNames =
        [ "filter"
          "sort-distinct"
          "derive-coerce"
          "group-agg"
          "limit"
          "div-by-zero"
          "float-divide"
          "unknown-column" ]

    /// The decimal shapes (Phase 277), one vector each after the sixteen above: a decimal column
    /// through every verb, the exact arithmetic, `Quotient` and `Rounded` under a stated rounding,
    /// `Round` / `Floor` / `Ceil` as their scale-0 specialisations, and four refusals — a decimal
    /// `Div`, a decimal beside a float, a float `Rounded`, and a scale past `1000`.
    let private decimalShapeNames =
        [ "decimal-filter"
          "decimal-project"
          "decimal-derive-exact"
          "decimal-quotient"
          "decimal-rounded-mod-abs"
          "decimal-round-floor-ceil"
          "decimal-cast"
          "decimal-group-agg"
          "decimal-join"
          "decimal-window"
          "decimal-pivot"
          "decimal-unpivot"
          "decimal-sort"
          "decimal-distinct"
          "decimal-limit"
          "decimal-union"
          "decimal-intersect"
          "decimal-except"
          "decimal-in-list"
          "decimal-div-refused"
          "decimal-float-refused"
          "decimal-rounded-float-refused"
          "decimal-quotient-scale-refused" ]

    /// The typing shapes (Phase 338), one vector each after the decimal ones, over the decimal
    /// table: a decided derive's column type over an empty frame and over an all-null one (an int
    /// and a decimal), a `Case` joining an int and a float (the cells decide), an unpivot of an int
    /// and a float value column over a full and an empty frame, and the float-beside-decimal
    /// refusal.
    let private typingShapeNames =
        [ "typed-derive-empty"
          "typed-derive-all-null"
          "typed-case-int-float"
          "typed-derive-decimal-empty"
          "typed-derive-decimal-all-null"
          "typed-unpivot-int-float"
          "typed-unpivot-empty"
          "typed-float-decimal-refused" ]

    /// The unit shapes (Phase 429), one vector each after the typing ones, over the unit table: a
    /// column's unit through every verb that keeps, composes or drops one, a conversion in each of
    /// its three accepted forms, and seven refusals — metres beside seconds in a derive, a filter, a
    /// `Greatest`, a join key and a union column, a scale of one dimension beside another, and a
    /// conversion across dimensions.
    let private unitShapeNames =
        [ "unit-divide"
          "unit-product-literal"
          "unit-convert"
          "unit-coalesce-case"
          "unit-compare-filter"
          "unit-group-agg"
          "unit-window"
          "unit-join-keep"
          "unit-union"
          "unit-pivot"
          "unit-unpivot-shared"
          "unit-unpivot-mixed"
          "unit-project-label"
          "unit-add-refused"
          "unit-scale-refused"
          "unit-convert-refused"
          "unit-compare-refused"
          "unit-greatest-refused"
          "unit-join-key-refused"
          "unit-union-refused" ]

    /// The repeated-name shapes (Phase 468, D35), one vector each after the unit ones, over the
    /// decimal table: a `Project`, a `GroupBy`, an `Unpivot` and a `Pivot` whose output would name a
    /// column twice, each refused.
    let private repeatShapeNames =
        [ "repeat-project-refused"
          "repeat-group-by-refused"
          "repeat-unpivot-refused"
          "repeat-pivot-refused" ]

    /// The power shapes (Phase 557, D43), one vector each after the repeat shapes, over the decimal
    /// table. Every one is a BYTE-EXACT vector (Phase 594, D54): an integer-exponent `Pow` runs the
    /// pinned routine, held equal bit for bit to the repeated-multiplication spelling up to the cube;
    /// every row of the special-value table is the table's; and a float-exponent `Pow`, `Exp`, `Ln`
    /// and `Log10` are the pinned `Elementary` routines. A decimal operand is refused.
    let private powerShapeNames =
        [ "power-int-exponent"
          "power-int-base"
          "power-cube-is-repeated-multiply"
          "power-special-values"
          "power-float-exponent"
          "power-exp"
          "power-ln-log10"
          "power-decimal-refused" ]

    /// The int32 overflow shapes (Phase 572, `DECISIONS.md` D45), one vector each after the power
    /// shapes, over the decimal table. Each of `Add`, `Sub`, `Mul` and integer `Pow` carries a vector
    /// past each edge of the int32 band, refused as the named `OverflowError`, and one in-band
    /// neighbour landing on the edges themselves, so a host that wraps or widens is red and a host that
    /// refuses too eagerly is red as well.
    let private overflowShapeNames =
        [ "overflow-add-above-refused"
          "overflow-add-below-refused"
          "overflow-add-in-band"
          "overflow-sub-above-refused"
          "overflow-sub-below-refused"
          "overflow-sub-in-band"
          "overflow-mul-above-refused"
          "overflow-mul-below-refused"
          "overflow-mul-in-band"
          "overflow-pow-above-refused"
          "overflow-pow-below-refused"
          "overflow-pow-in-band" ]

    /// The ordering-key shapes (Phase 584, `DECISIONS.md` D46), one vector each after the overflow
    /// shapes, over the decimal table: a key a `Sort`, the fused `Sort` + `Limit`, or a `Window`'s
    /// partition or order takes from the pipeline that names no column is refused as the named
    /// `UnknownColumn` (Phases 412 and 441), and each refusal has an in-schema neighbour answered.
    let private orderingShapeNames =
        [ "ordering-sort-unknown-key-refused"
          "ordering-sort-known-key"
          "ordering-pivot-sort-unknown-key-refused"
          "ordering-pivot-sort-known-key"
          "ordering-sort-limit-unknown-key-refused"
          "ordering-sort-limit-known-key"
          "ordering-window-partition-unknown-key-refused"
          "ordering-window-order-unknown-key-refused"
          "ordering-window-known-keys" ]

    /// The union typing shapes (Phase 584, D46), one vector each after the ordering shapes: a pair of
    /// one type, a pair the column-type join widens (an int beside a float is a float), a pair with no
    /// join refused as the named `TypeError`, and sides whose names differ refused as `JoinError`.
    let private unionShapeNames =
        [ "union-same-types"
          "union-int-float-widens"
          "union-string-int-refused"
          "union-name-mismatch-refused" ]

    /// The named-function and curve shapes (Phase 596, `DECISIONS.md` D48), one vector each after the
    /// union shapes, over the decimal table. `function-call` derives one column through a call and one
    /// through its body spelled out, and a third that compares them, so a host reads the expansion law
    /// off the vector; each registration refusal names its class. The curve shapes run every kind under
    /// both outside policies over the float column and over fixed probes below, between, on and above
    /// the knots, whatever the draw; and they name the knot and operand refusals.
    let private functionShapeNames =
        [ "function-call"
          "function-nested-defaults"
          "function-recursive-refused"
          "function-unknown-refused"
          "function-arity-refused"
          "function-oversize-refused"
          "curve-linear"
          "curve-step"
          "curve-monotone-cubic"
          "curve-at-knots"
          "curve-int-operand"
          "curve-knots-refused"
          "curve-decimal-refused" ]

    /// The regression shapes (Phase 592, `DECISIONS.md` D53), one vector each after the function and curve
    /// shapes, over the fit table (ten fixed rows, whatever the draw): ordinary least squares, a grouped
    /// summary, a categorical term, an interaction and a polynomial, an aliased column named with a null
    /// estimate, two nearly collinear terms, weights with a zero and a ridge penalty, an offset without an
    /// intercept, fitted values over a listwise deletion, a decimal response's residuals and summary, and
    /// the two refusals by name. Then (Phase 595, `DECISIONS.md` D55) the log-link families: Poisson's
    /// coefficients, a grouped Poisson summary carrying the iteration count, Poisson means under an offset,
    /// Gamma's coefficients over a categorical term, a weighted Gamma summary, and the four IRLS refusals by
    /// name — a response outside each family, separation, and no convergence.
    let private fitShapeNames =
        [ "fit-ols"
          "fit-grouped-summary"
          "fit-categorical"
          "fit-interaction-polynomial"
          "fit-rank-deficient"
          "fit-ill-conditioned"
          "fit-weighted-ridge"
          "fit-offset-no-intercept"
          "fit-fitted-listwise"
          "fit-decimal-residuals"
          "fit-decimal-summary"
          "fit-binomial-response-refused"
          "fit-nonfinite-refused"
          "fit-poisson"
          "fit-poisson-summary"
          "fit-poisson-offset-fitted"
          "fit-gamma"
          "fit-gamma-weighted-summary"
          "fit-poisson-response-refused"
          "fit-gamma-response-refused"
          "fit-poisson-separation-refused"
          "fit-poisson-not-converged-refused" ]

    /// The prediction shapes (Phase 597, `DECISIONS.md` D56), over the same table, which is also each
    /// model's training rows: the training rows scored on the response scale (each prediction its row's
    /// fitted value), a grouped model over a categorical term with a prediction interval, a confidence
    /// interval on the link scale, Poisson and Gamma means with intervals read from the normal and the
    /// t quantiles, a coefficient table's point estimates, and the five refusals by name — a level that
    /// is not a coverage (Phase 618: a level of one; any level strictly between zero and one is
    /// admissible since the t table went, `DECISIONS.md` D79), a prediction interval outside the
    /// gaussian family, a level the training rows did not hold, a term a coefficient table lacks, and
    /// a group the model has none for.
    let private predictShapeNames =
        [ "predict-training"
          "predict-grouped-prediction-interval"
          "predict-confidence-link"
          "predict-poisson-response"
          "predict-gamma-link"
          "predict-coefficients"
          "predict-level-refused"
          "predict-poisson-prediction-refused"
          "predict-unseen-level-refused"
          "predict-missing-term-refused"
          "predict-unknown-group-refused" ]

    /// The family and standard-error shapes (Phase 598, `DECISIONS.md` D57), over the fit table: quasi-Poisson's
    /// grouped summary, carrying its Pearson dispersion; Tweedie at p = 1.5 over the coefficients and over a
    /// weighted summary; least squares with each sandwich variant HC0 to HC3 (unweighted, grouped, weighted
    /// with a zero weight, and over a categorical term); Poisson and Tweedie coefficient tables with robust
    /// errors; and the four refusals by name — a Tweedie power between zero and one, a response outside
    /// Tweedie's range for its power, robust errors beside a ridge penalty, and a prediction from a model
    /// whose errors are robust.
    let private fitFamilyShapeNames =
        [ "fit-quasipoisson-summary"
          "fit-tweedie"
          "fit-tweedie-weighted-summary"
          "fit-ols-hc0"
          "fit-ols-hc1-grouped"
          "fit-ols-hc2-weighted"
          "fit-ols-hc3-categorical"
          "fit-poisson-hc3"
          "fit-tweedie-hc1"
          "fit-tweedie-power-refused"
          "fit-tweedie-response-refused"
          "fit-robust-ridge-refused"
          "predict-robust-refused" ]

    /// The general GLM shapes (Phase 600, `DECISIONS.md` D58), over the fit table: a 0/1 outcome derived
    /// from `n` and `z` (one where `n > 0` or `z > 8.5`) under the logit, probit and cloglog
    /// links and quasi-binomial; a proportion `(n + 2)/4` with the weights as trials; Poisson under the
    /// identity and square-root links; Gamma under its canonical inverse link; inverse Gaussian under
    /// its canonical inverse-square link; Gaussian under the log link; the negative binomial with θ fixed
    /// and estimated; predictions on the response scale under the logit and inverse links; and the
    /// refusals by name: a separated outcome, a Poisson identity mean below zero, a θ with no estimate,
    /// and a prediction whose linear predictor has no mean.
    let private glmShapeNames =
        [ "fit-logit"
          "fit-probit-summary"
          "fit-cloglog-fitted"
          "fit-quasibinomial-summary"
          "fit-binomial-proportion"
          "fit-poisson-identity"
          "fit-poisson-sqrt-summary"
          "fit-gamma-inverse"
          "fit-inverse-gaussian-summary"
          "fit-gaussian-log"
          "fit-negbin-fixed"
          "fit-negbin-summary"
          "predict-logit-response"
          "predict-gamma-inverse-response"
          "fit-separation-refused"
          "fit-poisson-identity-range-refused"
          "fit-negbin-theta-refused"
          "predict-identity-range-refused" ]

    /// The seeded shapes (Phase 621, `DECISIONS.md` D76), over the seeded table: k-means over the
    /// four-cluster plane answering its assignments, its centres and its summary with the silhouette
    /// over three seedings; a grouped, standardised clustering of int, float and decimal features; a
    /// spend-and-visits profile (a decimal and an int feature, standardised, four seedings); a derived
    /// feature; rows that coincide, where a cluster left empty is re-seeded; bootstrap replicates of
    /// int, float and decimal aggregates; a grouped summary with its percentile interval; whole
    /// clusters drawn; a decimal aggregate's summary; and the refusals by name.
    let private seededShapeNames =
        [ "kmeans-plane-assignments"
          "kmeans-plane-centres"
          "kmeans-plane-summary-silhouette"
          "kmeans-grouped-standardised-centres"
          "kmeans-profile-decimal-assignments"
          "kmeans-derived-feature-summary"
          "kmeans-coincident-rows"
          "bootstrap-replicates"
          "bootstrap-grouped-summary"
          "bootstrap-cluster-replicates"
          "bootstrap-decimal-summary"
          "kmeans-k-refused"
          "kmeans-rows-refused"
          "kmeans-null-feature-refused"
          "kmeans-no-features-refused"
          "kmeans-string-feature-refused"
          "bootstrap-zero-replicates-refused"
          "bootstrap-null-cluster-refused"
          "bootstrap-aggregate-refused"
          "bootstrap-level-refused" ]

    /// The weighted shapes (Phase 617, `docs/decisions/D0617.1.md`), over the weighted table: the four
    /// weighted aggregates per group under weights of one, equal weights, weights spanning `1e-6` to
    /// `1e6` and design weights over a base carrying a null value and a null weight; an int and a
    /// decimal source read as floats; a bootstrap of a weighted mean; and the refusals by name.
    let private weightedShapeNames =
        [ "weighted-ones"
          "weighted-equal"
          "weighted-span"
          "weighted-design"
          "weighted-int-decimal"
          "weighted-bootstrap-replicates"
          "weighted-negative-weight-refused"
          "weighted-weight-missing-refused"
          "weighted-weight-unread-refused"
          "weighted-pivot-refused" ]

    /// The 64-bit integer shapes (Phase 895, D895.1), one vector each after the weighted ones, over the
    /// 64-bit integer table: a column across the 32-bit boundary and past 2^53 through every verb, its
    /// arithmetic with an int and a decimal, each cast, each aggregate, a grouping, join, sort and window
    /// key, and the refusals by name — a float beside it, a division, a transcendental function, and
    /// each overflow, none wrapped.
    let private int64ShapeNames =
        [ "int64-filter"
          "int64-compare-int"
          "int64-compare-decimal"
          "int64-derive-int"
          "int64-derive-decimal"
          "int64-scalar"
          "int64-cast-out"
          "int64-cast-in"
          "int64-group-agg"
          "int64-group-key"
          "int64-join"
          "int64-join-int"
          "int64-sort"
          "int64-distinct"
          "int64-window"
          "int64-window-order"
          "int64-pivot"
          "int64-unpivot"
          "int64-union"
          "int64-in-list"
          "int64-float-refused"
          "int64-div-refused"
          "int64-sqrt-refused"
          "int64-add-overflow-refused"
          "int64-sum-overflow-refused"
          "int64-window-overflow-refused"
          "int64-cast-overflow-refused" ]

    /// The downsampling shapes (Phase 852, `docs/decisions/D0852.1.md`), one vector each after the 64-bit
    /// integer ones, each over its own series: `Lttb` over a monotone series, a spike and a trough narrower
    /// than a bucket, an equal-area tie, repeated instants with fractions, gaps and withheld rows, and a
    /// series within its threshold; `EnvelopeBin` over the spike, the instants, the gaps and withheld rows,
    /// a date ordering with decimal values, and an ordering of one value with 64-bit integer values; and the
    /// refusals by name.
    let private downsampleShapeNames =
        [ "lttb-monotone"
          "lttb-spike"
          "lttb-tie"
          "lttb-instants"
          "lttb-gaps-withheld"
          "lttb-within-threshold"
          "envelope-spike"
          "envelope-instants"
          "envelope-gaps-withheld"
          "envelope-date-decimal"
          "envelope-one-span"
          "lttb-threshold-refused"
          "envelope-buckets-refused"
          "lttb-decreasing-refused"
          "envelope-withheld-type-refused" ]

    /// The casts of a decimal at the ends of the 64-bit range (Phase 826, `docs/decisions/D0826.1.md`), one
    /// vector each after every earlier shape, over the 64-bit integer table: the least and the greatest
    /// value, bare and with a fraction, and the refusals one past either end and past int32.
    let private int64EndShapeNames =
        [ "int64-cast-decimal-ends"
          "int64-cast-decimal-below-overflow-refused"
          "int64-cast-decimal-above-overflow-refused"
          "int64-cast-decimal-int-overflow-refused" ]

    /// Every shape after the base draws, in the order the iterations take them.
    let private drawnShapeNames =
        decimalShapeNames
        @ typingShapeNames
        @ unitShapeNames
        @ repeatShapeNames
        @ powerShapeNames
        @ overflowShapeNames
        @ orderingShapeNames
        @ unionShapeNames
        @ functionShapeNames
        @ fitShapeNames
        @ predictShapeNames
        @ fitFamilyShapeNames
        @ glmShapeNames
        @ seededShapeNames
        @ weightedShapeNames
        @ int64ShapeNames
        @ downsampleShapeNames
        @ int64EndShapeNames

    /// Every shape a vector is rendered for, in the order the iterations take them.
    let shapeNames = baseShapeNames @ drawnShapeNames

    /// The sample size: the sixteen base draws, then one draw per decimal and typing shape.
    let iterations = baseIterations + List.length drawnShapeNames

    /// The shape iteration `i` takes.
    let shapeOf (i: int) : string =
        if i < baseIterations then
            List.item (i % List.length baseShapeNames) baseShapeNames
        else
            List.item (i - baseIterations) drawnShapeNames

    let private agg name fn ofCol : Agg =
        { Name = name
          Fn = fn
          Of = ofCol
          Weight = None }

    /// A decimal cell from a count of hundredths, through the canonicalising constructor.
    let cents (c: int) : Cell =
        let a = abs c

        let text =
            (if c < 0 then "-" else "")
            + string (a / 100)
            + "."
            + (string (a % 100)).PadLeft(2, '0')

        Cell.decimal text |> Option.defaultValue Null

    /// The decimal draw's table (Phase 277): a tie-heavy string key, a decimal column carrying
    /// nulls, an int column and a float column.
    let decimalTable (rows: int) (offset: int) : Table =
        let keys = [| "a"; "b"; "c" |]
        let g = [ for i in 0 .. rows - 1 -> Str keys[i % 3] ]
        let v = [ for i in 0 .. rows - 1 -> Int(i * 2 - offset) ]
        let w = [ for i in 0 .. rows - 1 -> Float(float (i + offset) / 4.0) ]

        let m =
            [ for i in 0 .. rows - 1 ->
                  if (i + offset) % 4 = 3 then
                      Null
                  else
                      cents ((i * 137 + offset * 25) % 500 - 200) ]

        { Schema =
            [ Field.create "g" StringType
              Field.create "m" DecimalType
              Field.create "v" IntType
              Field.create "w" FloatType ]
          Columns =
            [ KitColumn.create "g" StringType g
              KitColumn.create "m" DecimalType m
              KitColumn.create "v" IntType v
              KitColumn.create "w" FloatType w ] }

    let private decimalPipelineOf (shape: string) (rows: int) (offset: int) : Transform list =
        let m = Col "m"

        let dec (t: string) =
            Lit(Cell.decimal t |> Option.defaultValue Null)
        // The second operand of a join or a set verb: the same table less its last row, so the two
        // share every row but one.
        let other = Embedded(decimalTable (rows - 1) offset)

        match shape with
        | "decimal-filter" -> [ Filter(Binary(Ge, m, dec "0.5")) ]
        | "decimal-project" -> [ Project [ "m", "amount"; "g", "g" ] ]
        | "decimal-derive-exact" ->
            [ Derive("t", Binary(Sub, Binary(Add, Binary(Mul, m, Lit(Int 3)), Col "v"), dec "0.05")) ]
        | "decimal-quotient" ->
            [ Derive(
                  "q",
                  Quotient(
                      m,
                      Lit(Int 3),
                      { Scale = Slot.Lit 4
                        Mode = RoundingMode.HalfEven }
                  )
              ) ]
        | "decimal-rounded-mod-abs" ->
            [ Derive(
                  "r",
                  Rounded(
                      Binary(Mod, ApplyFn(Abs, [ m ]), dec "0.7"),
                      { Scale = Slot.Lit 1
                        Mode = RoundingMode.HalfUp }
                  )
              ) ]
        | "decimal-round-floor-ceil" ->
            [ Derive("r", ApplyFn(Round, [ m ]))
              Derive("lo", ApplyFn(Floor, [ m ]))
              Derive("hi", ApplyFn(Ceil, [ m ])) ]
        | "decimal-cast" -> [ Derive("c", Cast(DecimalType, Col "w")); Derive("f", Cast(FloatType, m)) ]
        | "decimal-group-agg" ->
            [ GroupBy(
                  [ "g" ],
                  [ agg "s" Sum "m"
                    agg "lo" Min "m"
                    agg "hi" Max "m"
                    agg "k" CountDistinct "m"
                    agg "mean" Mean "m" ]
              ) ]
        | "decimal-join" -> [ Join(other, [ "m", "m" ], Inner) ]
        | "decimal-window" ->
            [ Window
                  { PartitionBy = [ "g" ]
                    OrderBy = [ "v", Asc ]
                    Fn = CumulSum
                    Of = "m"
                    As = "run" } ]
        | "decimal-pivot" ->
            [ Pivot
                  { Index = [ "v" ]
                    On = "g"
                    Values = "m"
                    Agg = Sum } ]
        | "decimal-unpivot" -> [ Unpivot([ "g" ], [ "m" ]) ]
        | "decimal-sort" -> [ Transform.sortBy [ "m", Desc ] ]
        | "decimal-distinct" -> [ Project [ "m", "m" ]; Distinct ]
        | "decimal-limit" -> [ Transform.sortBy [ "m", Asc ]; Transform.limit 2 1 ]
        | "decimal-union" -> [ Union other ]
        | "decimal-intersect" -> [ Intersect other ]
        | "decimal-except" -> [ Except other ]
        // The items: the decimal the table holds at row 1, an int, and a decimal it does not hold.
        | "decimal-in-list" ->
            [ Filter(InList(m, [ cents ((137 + offset * 25) % 500 - 200) |> Lit; Lit(Int 2); dec "9.99" ])) ]
        | "decimal-div-refused" -> [ Derive("q", Binary(Div, m, Lit(Int 2))) ]
        | "decimal-float-refused" -> [ Derive("x", Binary(Add, m, Col "w")) ]
        // ---- Phase 338: the derived column typed by its expression ----
        | "typed-derive-empty" -> [ Filter(Lit(Bool false)); Derive("t", Binary(Add, Col "v", Lit(Int 1))) ]
        | "typed-derive-all-null" -> [ Derive("t", Case([ IsNull(Col "g"), Col "v" ], Lit Null)) ]
        | "typed-case-int-float" -> [ Derive("t", Case([ Binary(Gt, Col "v", Lit(Int 0)), Col "v" ], Col "w")) ]
        | "typed-derive-decimal-empty" -> [ Filter(Lit(Bool false)); Derive("t", Binary(Mul, m, Col "v")) ]
        | "typed-derive-decimal-all-null" -> [ Filter(IsNull m); Derive("t", Binary(Add, m, Lit(Int 1))) ]
        | "typed-unpivot-int-float" -> [ Unpivot([ "g" ], [ "v"; "w" ]) ]
        | "typed-unpivot-empty" -> [ Filter(Lit(Bool false)); Unpivot([ "g" ], [ "v"; "w" ]) ]
        | "typed-float-decimal-refused" -> [ Derive("t", Case([ Binary(Gt, Col "v", Lit(Int 0)), Col "w" ], m)) ]
        | "repeat-project-refused" -> [ Project [ "m", "x"; "v", "x" ] ]
        | "repeat-group-by-refused" -> [ GroupBy([ "g" ], [ agg "g" Sum "v" ]) ]
        | "repeat-unpivot-refused" -> [ Derive("variable", Col "g"); Unpivot([ "variable" ], [ "v"; "w" ]) ]
        | "repeat-pivot-refused" ->
            [ Derive("a", Col "v")
              Pivot
                  { Index = [ "a" ]
                    On = "g"
                    Values = "w"
                    Agg = Sum } ]
        | "decimal-rounded-float-refused" ->
            [ Derive(
                  "r",
                  Rounded(
                      Col "w",
                      { Scale = Slot.Lit 2
                        Mode = RoundingMode.HalfEven }
                  )
              ) ]
        | _ ->
            [ Derive(
                  "q",
                  Quotient(
                      m,
                      Lit(Int 3),
                      { Scale = Slot.Lit 1001
                        Mode = RoundingMode.Down }
                  )
              ) ]

    let private unitOf (text: string) : UnitOfMeasure =
        match Unit.parse text with
        | Ok u -> u
        | Error _ -> Unit.dimensionless

    /// The unit table (Phase 429): a key, a distance in metres (labelled), two elapsed times in
    /// seconds, a mass in kilograms, the distance again in kilometres, and a unitless count that
    /// carries a label and a description. `distanceUnit` is the unit `d` is declared in — `m` for
    /// every shape but the union refusal's second operand, which declares it in `km`.
    let unitTable (distanceUnit: string) (rows: int) (offset: int) : Table =
        let keys = [| "a"; "b"; "c" |]
        let g = [ for i in 0 .. rows - 1 -> Str keys[i % 3] ]

        let d =
            [ for i in 0 .. rows - 1 ->
                  if (i + offset) % 4 = 3 then
                      Null
                  else
                      Int((i + 1) * 100 + offset * 10) ]

        let t =
            [ for i in 0 .. rows - 1 ->
                  if (i + offset) % 5 = 4 then
                      Null
                  else
                      Float(float (i + 1 + offset) * 2.5) ]

        let h = [ for i in 0 .. rows - 1 -> Float(float (i + offset) + 0.5) ]
        let w = [ for i in 0 .. rows - 1 -> Float(float (i * 3 + offset) / 4.0) ]

        let dk =
            [ for i in 0 .. rows - 1 -> Float(float ((i + 1) * 100 + offset * 10) / 1000.0) ]

        let n = [ for i in 0 .. rows - 1 -> Int(i + offset) ]

        { Schema =
            [ Field.create "g" StringType
              Field.create "d" IntType
              |> Field.withUnit (unitOf distanceUnit)
              |> Field.withLabel "Distance"
              Field.create "t" FloatType |> Field.withUnit (unitOf "s")
              Field.create "h" FloatType |> Field.withUnit (unitOf "s")
              Field.create "w" FloatType |> Field.withUnit (unitOf "kg")
              Field.create "dk" FloatType |> Field.withUnit (unitOf "km")
              Field.create "n" IntType
              |> Field.withLabel "Count"
              |> Field.withDescription "How many" ]
          Columns =
            [ KitColumn.create "g" StringType g
              KitColumn.create "d" IntType d
              KitColumn.create "t" FloatType t
              KitColumn.create "h" FloatType h
              KitColumn.create "w" FloatType w
              KitColumn.create "dk" FloatType dk
              KitColumn.create "n" IntType n ] }

    let private unitPipelineOf (shape: string) (rows: int) (offset: int) : Transform list =
        let d = Col "d"
        let t = Col "t"
        // The second operand of a join or a set verb: the same table less its last row.
        let other = Embedded(unitTable "m" (rows - 1) offset)

        let win fn ofCol asCol : Transform =
            Window
                { PartitionBy = [ "g" ]
                  OrderBy = [ "n", Asc ]
                  Fn = fn
                  Of = ofCol
                  As = asCol }

        match shape with
        | "unit-divide" -> [ Derive("v", Binary(Div, d, t)); Derive("r", Binary(Div, Lit(Float 1.0), t)) ]
        | "unit-product-literal" -> [ Derive("a", Binary(Mul, d, Lit(Int 2))); Derive("b", Binary(Mul, d, d)) ]
        | "unit-convert" ->
            [ Derive("k", Convert(d, unitOf "km"))
              Derive("s", Binary(Add, Convert(Col "dk", unitOf "m"), d))
              Derive("tag", Convert(Lit(Int 5), unitOf "m"))
              Derive("same", Convert(d, unitOf "m")) ]
        | "unit-coalesce-case" ->
            [ Derive("c", Coalesce [ d; Lit(Int 0) ])
              Derive("e", Case([ Binary(Gt, Col "n", Lit(Int 1)), d ], Binary(Sub, d, Lit(Int 1))))
              Derive("lo", ApplyFn(Least, [ t; Col "h" ])) ]
        | "unit-compare-filter" ->
            [ Filter(Binary(Gt, d, Convert(Col "dk", unitOf "m")))
              Filter(Binary(Lt, t, Lit(Float 100.0))) ]
        | "unit-group-agg" ->
            [ GroupBy([ "g" ], [ agg "s" Sum "w"; agg "n" Count "n"; agg "m" Mean "d"; agg "x" Max "t" ]) ]
        | "unit-window" -> [ win Lag "w" "prev"; win CumulSum "d" "run"; win RowNumber "n" "rn" ]
        | "unit-join-keep" -> [ Join(other, [ "g", "g" ], Inner) ]
        | "unit-union" -> [ Union other ]
        | "unit-pivot" ->
            [ Pivot
                  { Index = [ "n" ]
                    On = "g"
                    Values = "w"
                    Agg = Sum } ]
        | "unit-unpivot-shared" -> [ Unpivot([ "g" ], [ "t"; "h" ]) ]
        | "unit-unpivot-mixed" -> [ Unpivot([ "g" ], [ "d"; "t" ]) ]
        | "unit-project-label" ->
            [ Transform.sortBy [ "n", Desc ]
              Transform.limit 2 0
              Project [ "d", "dist"; "n", "n" ] ]
        | "unit-add-refused" -> [ Derive("x", Binary(Add, d, t)) ]
        | "unit-scale-refused" -> [ Derive("x", Binary(Add, Col "dk", d)) ]
        | "unit-convert-refused" -> [ Derive("x", Convert(d, unitOf "s")) ]
        | "unit-compare-refused" -> [ Filter(Binary(Gt, d, t)) ]
        | "unit-greatest-refused" -> [ Derive("x", ApplyFn(Greatest, [ Col "w"; t ])) ]
        | "unit-join-key-refused" -> [ Join(other, [ "d", "t" ], Inner) ]
        | _ -> [ Union(Embedded(unitTable "km" (rows - 1) offset)) ]

    /// The power shapes (Phase 557, D43) over the decimal table: `v` an int, `w` a float at or above
    /// zero, `m` a decimal. No vector answers a non-finite float — the wire carries none — so the
    /// table's `Inf` rows (an `exp` overflow, `ln Inf`) are held by the evaluator's own suite alone.
    let private powerPipelineOf (shape: string) : Transform list =
        let w = Col "w"
        let fl (f: float) = Lit(Float f)
        let pow b e = ApplyFn(Pow, [ b; e ])

        match shape with
        | "power-int-exponent" -> [ Derive("cube", pow w (Lit(Int 3))); Derive("recip", pow w (Lit(Int -2))) ]
        | "power-int-base" ->
            [ Derive("sq", pow (Col "v") (Lit(Int 2)))
              Derive("inv", pow (Col "v") (Lit(Int -1))) ]
        | "power-cube-is-repeated-multiply" ->
            [ Derive("routine", pow w (Lit(Int 3)))
              Derive("spelled", Binary(Mul, Binary(Mul, w, w), w))
              Derive("same", Binary(Eq, Col "routine", Col "spelled")) ]
        | "power-special-values" ->
            [ Derive("zeroZero", pow (fl 0.0) (fl 0.0))
              Derive("oneToAny", pow (fl 1.0) (fl 2.5))
              Derive("zeroNeg", pow (fl 0.0) (fl -1.0))
              Derive("negNonInt", pow (fl -8.0) (fl (1.0 / 3.0)))
              Derive("negIntegral", pow (fl -2.0) (fl 2.0))
              Derive("intRecip", pow (Lit(Int 2)) (Lit(Int -1)))
              Derive("intZeroNeg", pow (Lit(Int 0)) (Lit(Int -2)))
              Derive("expUnder", ApplyFn(Exp, [ fl -746.0 ]))
              Derive("lnOne", ApplyFn(Ln, [ fl 1.0 ]))
              Derive("lnZero", ApplyFn(Ln, [ fl 0.0 ]))
              Derive("lnNeg", ApplyFn(Ln, [ fl -1.0 ]))
              Derive("log10Zero", ApplyFn(Log10, [ Lit(Int 0) ])) ]
        | "power-float-exponent" -> [ Derive("p", pow w (Binary(Add, w, fl 0.5))) ]
        | "power-exp" -> [ Derive("e", ApplyFn(Exp, [ Binary(Sub, Binary(Mul, w, fl 3.0), fl 2.0) ])) ]
        | "power-ln-log10" ->
            [ Derive("l", ApplyFn(Ln, [ Binary(Add, w, fl 0.25) ]))
              Derive("l10", ApplyFn(Log10, [ Binary(Add, w, fl 1.0) ])) ]
        | _ -> [ Derive("p", pow (Col "m") (Lit(Int 2))) ]

    /// The int32 overflow shapes (Phase 572, D45). Each operand is first derived into a column, so the
    /// operation runs over a column as a host's kernel would rather than over two literals; every row
    /// carries the same values, so the answer does not depend on the draw. An in-band shape lands
    /// exactly on `Int32.MaxValue` and `Int32.MinValue` where the operator can reach them.
    let private overflowPipelineOf (shape: string) : Transform list =
        let i (n: int) = Lit(Int n)
        let hi = System.Int32.MaxValue
        let lo = System.Int32.MinValue
        let pow b e = ApplyFn(Pow, [ b; e ])

        let past (a: int) (op: BinOp) (b: int) =
            [ Derive("a", i a); Derive("o", Binary(op, Col "a", i b)) ]

        let inBand (op: BinOp) (up: int) (down: int) =
            [ Derive("hi", i (hi - 1))
              Derive("lo", i (lo + 1))
              Derive("top", Binary(op, Col "hi", i up))
              Derive("bottom", Binary(op, Col "lo", i down)) ]

        match shape with
        | "overflow-add-above-refused" -> past hi Add 1
        | "overflow-add-below-refused" -> past lo Add -1
        | "overflow-add-in-band" -> inBand Add 1 -1
        | "overflow-sub-above-refused" -> past hi Sub -1
        | "overflow-sub-below-refused" -> past lo Sub 1
        | "overflow-sub-in-band" -> inBand Sub -1 1
        // `MinValue * -1` is 2^31, the negation no int32 holds; the other edge is a product past it.
        | "overflow-mul-above-refused" -> past lo Mul -1
        | "overflow-mul-below-refused" -> past -65536 Mul 32769
        | "overflow-mul-in-band" ->
            [ Derive("a", i 65536)
              Derive("top", Binary(Mul, Col "a", i 32767))
              Derive("bottom", Binary(Mul, Col "a", i -32768))
              Derive("max", i hi)
              Derive("negated", Binary(Mul, Col "max", i -1)) ]
        // 2^31 is one past the band; (-1291)^3 is past its lower edge by its final product.
        | "overflow-pow-above-refused" -> [ Derive("a", i 2); Derive("o", pow (Col "a") (i 31)) ]
        | "overflow-pow-below-refused" -> [ Derive("a", i -1291); Derive("o", pow (Col "a") (i 3)) ]
        | _ ->
            [ Derive("two", i -2)
              Derive("bottom", pow (Col "two") (i 31))
              Derive("c", i 1290)
              Derive("top", pow (Col "c") (i 3))
              Derive("nc", i -1290)
              Derive("low", pow (Col "nc") (i 3)) ]

    /// The ordering-key shapes (Phase 584, D46) over the decimal table (`g`, `m`, `v`, `w`). The
    /// absent key is `revenue`, the reported shape's; the pivot spreads `g` (whose `a`, `b` and `c`
    /// every table of three rows or more carries) over the index `v`.
    let private orderingPipelineOf (shape: string) : Transform list =
        let pivot =
            Pivot
                { Index = [ "v" ]
                  On = "g"
                  Values = "w"
                  Agg = Sum }

        let window partition order =
            Window
                { PartitionBy = partition
                  OrderBy = order
                  Fn = RowNumber
                  Of = "v"
                  As = "rn" }

        match shape with
        | "ordering-sort-unknown-key-refused" -> [ Transform.sortBy [ "revenue", Desc ] ]
        | "ordering-sort-known-key" -> [ Transform.sortBy [ "w", Desc; "g", Asc ] ]
        | "ordering-pivot-sort-unknown-key-refused" -> [ pivot; Transform.sortBy [ "revenue", Desc ] ]
        | "ordering-pivot-sort-known-key" -> [ pivot; Transform.sortBy [ "a", Desc; "v", Asc ] ]
        | "ordering-sort-limit-unknown-key-refused" -> [ Transform.sortBy [ "revenue", Desc ]; Transform.limit 2 0 ]
        | "ordering-sort-limit-known-key" -> [ Transform.sortBy [ "v", Desc ]; Transform.limit 2 0 ]
        | "ordering-window-partition-unknown-key-refused" -> [ window [ "dept" ] [ "v", Asc ] ]
        | "ordering-window-order-unknown-key-refused" -> [ window [ "g" ] [ "revenue", Asc ] ]
        | _ -> [ window [ "g" ] [ "v", Asc ] ]

    /// The union typing shapes (Phase 584, D46). The left side is the decimal table's `g` and `v`, the
    /// int column renamed `x`; the right side is `rows - 1` rows of `g` and one column whose type the
    /// shape decides, so the pair the union meets is exactly the one the shape names.
    let private unionPipelineOf (shape: string) (rows: int) : Transform list =
        let keys = [| "a"; "b"; "c" |]
        let n = rows - 1

        let right (name: string) (ty: ColumnType) (cells: Cell list) =
            Embedded
                { Schema = [ Field.create "g" StringType; Field.create name ty ]
                  Columns =
                    [ KitColumn.create "g" StringType [ for i in 0 .. n - 1 -> Str keys[i % 3] ]
                      KitColumn.create name ty cells ] }

        let ints = [ for i in 0 .. n - 1 -> Int(i * 5 - 3) ]

        let other =
            match shape with
            | "union-same-types" -> right "x" IntType ints
            | "union-int-float-widens" -> right "x" FloatType [ for i in 0 .. n - 1 -> Float(float i + 0.5) ]
            | "union-string-int-refused" -> right "x" StringType [ for i in 0 .. n - 1 -> Str(string i) ]
            | _ -> right "y" IntType ints

        [ Project [ "g", "g"; "v", "x" ]; Union other ]

    /// The named-function and curve shapes (Phase 596, D48). The Hill curve's exponent is an int, so
    /// every power in it runs the exact integer routine and the vectors are pinned bytes.
    let private functionPipelineOf (shape: string) : Transform list =
        let w = Col "w"
        let fl (f: float) = Lit(Float f)
        let pow b e = ApplyFn(Pow, [ b; e ])
        let arg (name: string) : FnParam = { Name = name; Default = None }

        let hillBody x a k =
            Binary(Div, pow x a, Binary(Add, pow x a, pow k a))

        let hill =
            Define
                { Name = "hill"
                  Params =
                    [ arg "x"
                      { Name = "a"
                        Default = Some(Slot.Lit(Int 2)) }
                      { Name = "k"
                        Default = Some(Slot.Lit(Float 1.5)) } ]
                  Body = hillBody (Arg "x") (Arg "a") (Arg "k") }

        let double' =
            Define
                { Name = "double"
                  Params = [ arg "v" ]
                  Body = Binary(Add, Arg "v", Arg "v") }

        let knots = [ 0.25, 1.0; 0.75, 3.0; 1.0, 3.0; 1.75, -0.5 ]
        let curve kind outside = Interpolate(w, knots, kind, outside)

        let probes = [ -1.0; 0.25; 0.5; 0.875; 1.0; 1.3; 1.75; 9.0 ]

        let bothPolicies (kind: InterpKind) =
            [ for outside, tag in [ InterpOutside.Clamp, "clamp"; InterpOutside.Null, "null" ] do
                  yield Derive(tag, curve kind outside)

                  for i, x in List.indexed probes -> Derive(tag + string i, Interpolate(fl x, knots, kind, outside)) ]

        match shape with
        | "function-call" ->
            [ hill
              Derive("h", Call("hill", [ w ]))
              Derive("byHand", hillBody w (Lit(Int 2)) (fl 1.5))
              Derive("same", Binary(Eq, Col "h", Col "byHand")) ]
        | "function-nested-defaults" ->
            [ double'
              Define
                  { Name = "shifted"
                    Params =
                      [ arg "v"
                        { Name = "by"
                          Default = Some(Slot.Lit(Int 10)) } ]
                    Body = Binary(Add, Call("double", [ Arg "v" ]), Arg "by") }
              Derive("s", Call("shifted", [ Col "v" ]))
              Derive("t", Call("shifted", [ Col "v"; Lit(Int -1) ])) ]
        | "function-recursive-refused" ->
            [ Define
                  { Name = "loop"
                    Params = [ arg "v" ]
                    Body = Call("loop", [ Arg "v" ]) }
              Derive("y", Call("loop", [ w ])) ]
        | "function-unknown-refused" -> [ double'; Derive("y", Call("triple", [ w ])) ]
        | "function-arity-refused" -> [ double'; Derive("y", Call("double", [ w; w ])) ]
        | "function-oversize-refused" ->
            // Nine doublings over a sum: 1,023 nodes in `d8`, past the 512-node bound.
            [ for i in 0..8 ->
                  Define
                      { Name = "d" + string i
                        Params = [ arg "v" ]
                        Body =
                          if i = 0 then
                              Binary(Add, Arg "v", Arg "v")
                          else
                              let inner = Call("d" + string (i - 1), [ Arg "v" ])
                              Binary(Add, inner, inner) } ]
            @ [ Derive("y", Call("d8", [ w ])) ]
        | "curve-linear" -> bothPolicies InterpKind.Linear
        | "curve-step" -> bothPolicies InterpKind.Step
        | "curve-monotone-cubic" -> bothPolicies InterpKind.MonotoneCubic
        | "curve-at-knots" ->
            knots
            |> List.mapi (fun i (x, _) ->
                Derive("k" + string i, Interpolate(fl x, knots, InterpKind.MonotoneCubic, InterpOutside.Null)))
        | "curve-int-operand" ->
            [ Derive(
                  "y",
                  Interpolate(Col "v", [ -3.0, -1.0; 0.0, 0.0; 6.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)
              ) ]
        | "curve-knots-refused" ->
            [ Derive("y", Interpolate(w, [ 0.0, 1.0; 0.0, 2.0 ], InterpKind.Linear, InterpOutside.Clamp)) ]
        | _ -> [ Derive("y", Interpolate(Col "m", knots, InterpKind.Linear, InterpOutside.Clamp)) ]

    /// The fit table (Phase 592, D53): ten fixed rows. `g` alternates `a` / `b`; `x` = i + 1 in metres;
    /// `z` = x + 1e-7·((7i mod 3) − 1), nearly collinear with `x`; `c` cycles `lo` / `mid` / `hi`; `n` =
    /// Int((3i mod 5) − 2), null at i = 4; `w` = Float(1 + (i mod 4) / 2), zero at i = 6; `y` =
    /// 2 + x/2 + ((37i mod 11) − 5)/10 in seconds; `m` = 1000 + 125i + ((53i mod 17) − 8) hundredths, a
    /// decimal.
    let fitTable: Table =
        let rows = 10
        let xs = [ for i in 0 .. rows - 1 -> float (i + 1) ]

        { Schema =
            [ Field.create "g" StringType
              Field.create "x" FloatType |> Field.withUnit (unitOf "m")
              Field.create "z" FloatType
              Field.create "c" StringType
              Field.create "n" IntType
              Field.create "w" FloatType
              Field.create "y" FloatType |> Field.withUnit (unitOf "s")
              Field.create "m" DecimalType ]
          Columns =
            [ KitColumn.create "g" StringType [ for i in 0 .. rows - 1 -> Str(if i % 2 = 0 then "a" else "b") ]
              KitColumn.create "x" FloatType [ for x in xs -> Float x ]
              KitColumn.create "z" FloatType [ for i in 0 .. rows - 1 -> Float(xs[i] + 1e-7 * float ((7 * i) % 3 - 1)) ]
              KitColumn.create
                  "c"
                  StringType
                  [ for i in 0 .. rows - 1 ->
                        Str(
                            match i % 3 with
                            | 0 -> "lo"
                            | 1 -> "mid"
                            | _ -> "hi"
                        ) ]
              KitColumn.create "n" IntType [ for i in 0 .. rows - 1 -> if i = 4 then Null else Int((3 * i) % 5 - 2) ]
              KitColumn.create
                  "w"
                  FloatType
                  [ for i in 0 .. rows - 1 -> Float(if i = 6 then 0.0 else 1.0 + float (i % 4) / 2.0) ]
              KitColumn.create
                  "y"
                  FloatType
                  [ for i in 0 .. rows - 1 -> Float(2.0 + xs[i] / 2.0 + float ((37 * i) % 11 - 5) / 10.0) ]
              KitColumn.create
                  "m"
                  DecimalType
                  [ for i in 0 .. rows - 1 -> cents (100000 + 12500 * i + (53 * i) % 17 - 8) ] ] }

    /// The regression shapes (Phase 592, D53) over `fitTable`.
    let rec private fitPipelineOf (shape: string) : Transform list =
        let x = Col "x"
        let ols = FitSpec.ols "y" [ "x", x ]

        // Phase 600: a 0/1 outcome, one where `n > 0` or `z > 8.5` (the classes overlapping along `x`),
        // and whole counts `(n + 2)`, four times over at the `hi` level of `c`, overdispersed against `z`.
        let binary =
            Derive(
                "b",
                Case(
                    [ Binary(Gt, Col "n", Lit(Int 0)), Lit(Float 1.0)
                      Binary(Gt, Col "z", Lit(Float 8.5)), Lit(Float 1.0) ],
                    Lit(Float 0.0)
                )
            )

        let binomial (link: FitLink) =
            { FitSpec.ols "b" [ "x", x ] with
                Family = FitFamily.Binomial
                Link = link }

        let counted =
            Derive(
                "k",
                Binary(
                    Mul,
                    Binary(Add, Col "n", Lit(Int 2)),
                    Case([ Binary(Eq, Col "c", Lit(Str "hi")), Lit(Int 4) ], Lit(Int 1))
                )
            )

        let negbin =
            { FitSpec.ols "k" [ "z", Col "z" ] with
                Family = FitFamily.NegativeBinomial None
                Link = FitLink.Log }

        let poisson =
            { ols with
                Family = FitFamily.Poisson
                Link = FitLink.Log }

        let gamma =
            { poisson with
                Family = FitFamily.Gamma }

        let tweedie =
            { poisson with
                Family = FitFamily.Tweedie 1.5 }

        match shape with
        | "fit-ols" -> [ Fit ols ]
        | "fit-grouped-summary" ->
            [ Fit
                  { ols with
                      GroupBy = [ "g" ]
                      Output = FitOutput.Summary } ]
        | "fit-categorical" -> [ Fit(FitSpec.ols "y" [ "x", x; "c", Col "c" ]) ]
        | "fit-interaction-polynomial" ->
            [ Fit(
                  FitSpec.ols
                      "y"
                      [ "x", x
                        "x:n", Binary(Mul, x, Col "n")
                        "x^2", ApplyFn(Pow, [ x; Lit(Int 2) ]) ]
              ) ]
        | "fit-rank-deficient" -> [ Fit(FitSpec.ols "y" [ "x", x; "twice", Binary(Mul, x, Lit(Float 2.0)) ]) ]
        | "fit-ill-conditioned" -> [ Fit(FitSpec.ols "y" [ "x", x; "z", Col "z" ]) ]
        | "fit-weighted-ridge" ->
            [ Fit
                  { ols with
                      Predictors = [ "x", x; "z", Col "z" ]
                      Weights = Some "w"
                      Ridge = Some(Slot.Lit 0.5) } ]
        | "fit-offset-no-intercept" ->
            [ Fit
                  { ols with
                      Intercept = false
                      Offset = Some(Lit(Float 2.0)) } ]
        | "fit-fitted-listwise" ->
            [ Fit
                  { ols with
                      Predictors = [ "x", x; "n", Col "n" ]
                      GroupBy = [ "g" ]
                      Output = FitOutput.Fitted } ]
        | "fit-decimal-residuals" ->
            [ Fit
                  { FitSpec.ols "m" [ "x", x ] with
                      Output = FitOutput.Residuals } ]
        | "fit-decimal-summary" ->
            [ Fit
                  { FitSpec.ols "m" [ "x", x ] with
                      GroupBy = [ "g" ]
                      Output = FitOutput.Summary } ]
        | "fit-binomial-response-refused" ->
            // Phase 600 (D58): the slot Phase 592 gave an unsupported pair, which the wire now refuses
            // at decode; a response above one is outside the binomial family.
            [ Fit
                  { ols with
                      Family = FitFamily.Binomial
                      Link = FitLink.Logit } ]
        | "fit-poisson" -> [ Fit poisson ]
        | "fit-poisson-summary" ->
            [ Fit
                  { poisson with
                      GroupBy = [ "g" ]
                      Output = FitOutput.Summary } ]
        | "fit-poisson-offset-fitted" ->
            [ Fit
                  { poisson with
                      Offset = Some(ApplyFn(Ln, [ Col "z" ]))
                      Output = FitOutput.Fitted } ]
        | "fit-gamma" ->
            [ Fit
                  { gamma with
                      Predictors = [ "x", x; "c", Col "c" ] } ]
        | "fit-gamma-weighted-summary" ->
            [ Fit
                  { gamma with
                      Weights = Some "w"
                      Output = FitOutput.Summary } ]
        | "fit-poisson-response-refused" -> [ Fit { poisson with Response = "n" } ]
        | "fit-gamma-response-refused" -> [ Fit { gamma with Response = "w" } ]
        | "fit-poisson-separation-refused" ->
            // The zero-weight row's own term is far out: its mean overflows whatever the slope.
            [ Fit
                  { poisson with
                      Predictors = [ "spike", Case([ Binary(Eq, Col "w", Lit(Float 0.0)), Lit(Float 1e6) ], Col "z") ]
                      Weights = Some "w" } ]
        | "fit-poisson-not-converged-refused" ->
            [ Fit
                  { poisson with
                      Control =
                          { MaxIter = Slot.Lit 2
                            Tol = Slot.Lit 1e-8 } } ]
        | "fit-nonfinite-refused" -> [ Fit(FitSpec.ols "y" [ "huge", Binary(Mul, x, Lit(Float 1e308)) ]) ]
        // Phase 598 (D57): the families and the sandwich.
        | "fit-quasipoisson-summary" ->
            [ Fit
                  { poisson with
                      Family = FitFamily.QuasiPoisson
                      GroupBy = [ "g" ]
                      Output = FitOutput.Summary } ]
        | "fit-tweedie" -> [ Fit tweedie ]
        | "fit-tweedie-weighted-summary" ->
            [ Fit
                  { tweedie with
                      Weights = Some "w"
                      Output = FitOutput.Summary } ]
        | "fit-ols-hc0" ->
            [ Fit
                  { ols with
                      StdErrors = FitStdErrors.HC0 } ]
        | "fit-ols-hc1-grouped" ->
            [ Fit
                  { ols with
                      GroupBy = [ "g" ]
                      StdErrors = FitStdErrors.HC1 } ]
        | "fit-ols-hc2-weighted" ->
            [ Fit
                  { ols with
                      Weights = Some "w"
                      StdErrors = FitStdErrors.HC2 } ]
        | "fit-ols-hc3-categorical" ->
            [ Fit
                  { FitSpec.ols "y" [ "x", x; "c", Col "c" ] with
                      StdErrors = FitStdErrors.HC3 } ]
        | "fit-poisson-hc3" ->
            [ Fit
                  { poisson with
                      StdErrors = FitStdErrors.HC3 } ]
        | "fit-tweedie-hc1" ->
            [ Fit
                  { tweedie with
                      Predictors = [ "x", x; "c", Col "c" ]
                      StdErrors = FitStdErrors.HC1 } ]
        | "fit-tweedie-power-refused" ->
            [ Fit
                  { tweedie with
                      Family = FitFamily.Tweedie 0.5 } ]
        | "fit-tweedie-response-refused" -> [ Fit { tweedie with Response = "n" } ]
        | "fit-robust-ridge-refused" ->
            [ Fit
                  { ols with
                      Ridge = Some(Slot.Lit 0.5)
                      StdErrors = FitStdErrors.HC3 } ]
        // Phase 600 (D58): the general GLM.
        | "fit-logit" -> [ binary; Fit(binomial FitLink.Logit) ]
        | "fit-probit-summary" ->
            [ binary
              Fit
                  { binomial FitLink.Probit with
                      Output = FitOutput.Summary } ]
        | "fit-cloglog-fitted" ->
            [ binary
              Fit
                  { binomial FitLink.Cloglog with
                      Output = FitOutput.Fitted } ]
        | "fit-quasibinomial-summary" ->
            [ binary
              Fit
                  { binomial FitLink.Logit with
                      Family = FitFamily.QuasiBinomial
                      Output = FitOutput.Summary } ]
        | "fit-binomial-proportion" ->
            [ Derive("p", Binary(Div, Cast(FloatType, Binary(Add, Col "n", Lit(Int 2))), Lit(Float 4.0)))
              Fit
                  { binomial FitLink.Logit with
                      Response = "p"
                      Weights = Some "w" } ]
        | "fit-poisson-identity" -> [ Fit { poisson with Link = FitLink.Identity } ]
        | "fit-poisson-sqrt-summary" ->
            [ Fit
                  { poisson with
                      Link = FitLink.Sqrt
                      Output = FitOutput.Summary } ]
        | "fit-gamma-inverse" -> [ Fit { gamma with Link = FitLink.Inverse } ]
        | "fit-inverse-gaussian-summary" ->
            [ Fit
                  { ols with
                      Family = FitFamily.InverseGaussian
                      Link = FitLink.InverseSquare
                      Output = FitOutput.Summary } ]
        | "fit-gaussian-log" -> [ Fit { ols with Link = FitLink.Log } ]
        | "fit-negbin-fixed" ->
            [ counted
              Fit
                  { negbin with
                      Family = FitFamily.NegativeBinomial(Some 2.0) } ]
        | "fit-negbin-summary" ->
            [ counted
              Fit
                  { negbin with
                      Output = FitOutput.Summary } ]
        | "fit-separation-refused" ->
            [ Derive("b", Case([ Binary(Gt, Col "z", Lit(Float 5.5)), Lit(Float 1.0) ], Lit(Float 0.0)))
              Fit(binomial FitLink.Logit) ]
        | "fit-poisson-identity-range-refused" ->
            // Counts zero up to the seventh row and steep after it: least squares from y + 0.1 crosses
            // zero, and no halving brings the mean back.
            [ Derive(
                  "k",
                  Case([ Binary(Gt, Col "z", Lit(Float 7.5)), Binary(Mul, Col "z", Lit(Float 30.0)) ], Lit(Float 0.0))
              )
              Fit
                  { poisson with
                      Response = "k"
                      Predictors = [ "z", Col "z" ]
                      Link = FitLink.Identity } ]
        | "fit-negbin-theta-refused" ->
            // Equal counts carry no overdispersion: the moment start for θ is infinite.
            [ Derive("k", Lit(Int 3)); Fit negbin ]
        | _ -> predictPipelineOf shape

    /// The prediction shapes (Phase 597, D56) over `fitTable`, each model trained on `fitTable` itself.
    and private predictPipelineOf (shape: string) : Transform list =
        let x = Col "x"
        let ols = FitSpec.ols "y" [ "x", x ]
        let training = Embedded fitTable

        let poisson =
            { ols with
                Family = FitFamily.Poisson
                Link = FitLink.Log }

        let predict (fit: FitSpec) = PredictSpec.ofTraining fit training

        let interval (kind: IntervalKind) (level: float) =
            Some { Kind = kind; Level = Slot.Lit level }

        let coefficients =
            match DataFrame.evalPipeline [ Fit ols ] fitTable with
            | Ok t -> Embedded t
            | Error e -> failwithf "the coefficient table: %s" (DataFrame.errorString e)

        // Phase 600: models over a 0/1 outcome are trained on the fit table with that outcome derived.
        let binaryTraining =
            match
                DataFrame.evalPipeline
                    [ Derive(
                          "b",
                          Case(
                              [ Binary(Gt, Col "n", Lit(Int 0)), Lit(Float 1.0)
                                Binary(Gt, Col "z", Lit(Float 8.5)), Lit(Float 1.0) ],
                              Lit(Float 0.0)
                          )
                      ) ]
                    fitTable
            with
            | Ok t -> Embedded t
            | Error e -> failwithf "the binary training table: %s" (DataFrame.errorString e)

        match shape with
        | "predict-logit-response" ->
            [ Predict
                  { PredictSpec.ofTraining
                        { FitSpec.ols "b" [ "x", x ] with
                            Family = FitFamily.Binomial
                            Link = FitLink.Logit }
                        binaryTraining with
                      Interval = interval IntervalKind.Confidence 0.95 } ]
        | "predict-gamma-inverse-response" ->
            [ Predict
                  { predict
                        { poisson with
                            Family = FitFamily.Gamma
                            Link = FitLink.Inverse } with
                      Interval = interval IntervalKind.Confidence 0.9 } ]
        | "predict-identity-range-refused" ->
            // The model's mean is positive over its training rows; at x = −10·x it is not.
            [ Derive("x", Binary(Mul, x, Lit(Float -10.0)))
              Predict(predict { poisson with Link = FitLink.Identity }) ]
        | "predict-training" -> [ Predict(predict ols) ]
        | "predict-grouped-prediction-interval" ->
            [ Predict
                  { predict
                        { ols with
                            Predictors = [ "x", x; "c", Col "c" ]
                            GroupBy = [ "g" ] } with
                      Interval = interval IntervalKind.Prediction 0.95 } ]
        | "predict-confidence-link" ->
            [ Predict
                  { predict { ols with Weights = Some "w" } with
                      Scale = PredictScale.Link
                      Interval = interval IntervalKind.Confidence 0.9 } ]
        | "predict-poisson-response" ->
            [ Predict
                  { predict poisson with
                      Interval = interval IntervalKind.Confidence 0.95 } ]
        | "predict-gamma-link" ->
            [ Predict
                  { predict
                        { poisson with
                            Family = FitFamily.Gamma
                            Predictors = [ "x", x; "c", Col "c" ] } with
                      Scale = PredictScale.Link
                      Interval = interval IntervalKind.Confidence 0.99 } ]
        | "predict-coefficients" ->
            [ Predict
                  { predict ols with
                      Model = PredictModel.Coefficients coefficients } ]
        | "predict-level-refused" ->
            [ Predict
                  { predict ols with
                      Interval = interval IntervalKind.Confidence 1.0 } ]
        | "predict-poisson-prediction-refused" ->
            [ Predict
                  { predict poisson with
                      Interval = interval IntervalKind.Prediction 0.95 } ]
        | "predict-unseen-level-refused" ->
            [ Derive("c", Lit(Str "top"))
              Predict(
                  predict
                      { ols with
                          Predictors = [ "x", x; "c", Col "c" ] }
              ) ]
        | "predict-missing-term-refused" ->
            [ Predict
                  { predict
                        { ols with
                            Predictors = [ "x", x; "z", Col "z" ] } with
                      Model = PredictModel.Coefficients coefficients } ]
        | "predict-robust-refused" ->
            [ Predict(
                  predict
                      { ols with
                          StdErrors = FitStdErrors.HC3 }
              ) ]
        | _ -> [ Derive("g", Lit(Str "c")); Predict(predict { ols with GroupBy = [ "g" ] }) ]

    /// Every fit shape's answer over `fitTable`, one line each — the shape, then the canonical wire string
    /// of the result table or `error <errorString>` — in shape order. The node leg prints it under
    /// Fable and the suite holds it equal to this host's, line for line (Phase 592): the estimates, the
    /// statistics, the decimal outputs and the refusals' texts, byte for byte.
    let fitRender () : string =
        fitShapeNames @ predictShapeNames @ glmShapeNames
        |> List.map (fun shape ->
            shape
            + " "
            + (match DataFrame.evalPipeline (fitPipelineOf shape) fitTable with
               | Ok t -> ColumnCodec.encode (Embedded t)
               | Error e -> "error " + DataFrame.errorString e))
        |> String.concat "\n"

    /// The seeded table (Phase 621): sixteen rows, four about each corner of a square of side ten in
    /// `(x, y)`, interleaved; two groups of eight (`g`); a label no step reads; an int and a decimal
    /// measure; the corner as a cluster name (`unit`); and two columns carrying one null each.
    let seededTable: Table =
        let rows = 16
        let corner i = i % 4
        let jitter i = float ((i * 7) % 5 - 2) / 8.0

        { Schema =
            [ Field.create "id" IntType
              Field.create "g" StringType
              Field.create "label" StringType
              Field.create "x" FloatType |> Field.withUnit (unitOf "m")
              Field.create "y" FloatType
              Field.create "n" IntType
              Field.create "m" DecimalType
              Field.create "unit" StringType
              Field.create "hole" StringType
              Field.create "gap" FloatType ]
          Columns =
            [ KitColumn.create "id" IntType [ for i in 0 .. rows - 1 -> Int i ]
              KitColumn.create "g" StringType [ for i in 0 .. rows - 1 -> Str(if i < 8 then "a" else "b") ]
              KitColumn.create "label" StringType [ for i in 0 .. rows - 1 -> Str("row-" + string i) ]
              KitColumn.create
                  "x"
                  FloatType
                  [ for i in 0 .. rows - 1 -> Float((if corner i % 2 = 1 then 10.0 else 0.0) + jitter i) ]
              KitColumn.create
                  "y"
                  FloatType
                  [ for i in 0 .. rows - 1 -> Float((if corner i >= 2 then 10.0 else 0.0) + jitter (i + 3)) ]
              KitColumn.create "n" IntType [ for i in 0 .. rows - 1 -> Int((i * 5) % 7 + 20 * (i % 3)) ]
              KitColumn.create "m" DecimalType [ for i in 0 .. rows - 1 -> cents (1250 * (i % 3) + (53 * i) % 17 * 10) ]
              KitColumn.create "unit" StringType [ for i in 0 .. rows - 1 -> Str("u" + string (corner i)) ]
              KitColumn.create "hole" StringType [ for i in 0 .. rows - 1 -> if i = 5 then Null else Str "h" ]
              KitColumn.create "gap" FloatType [ for i in 0 .. rows - 1 -> if i = 3 then Null else Float(float i) ] ] }

    /// The seeded shapes (Phase 621, D76) over `seededTable`.
    let private seededPipelineOf (shape: string) : Transform list =
        let plane = KMeansSpec.create [ "x", Col "x"; "y", Col "y" ] 4 20261111L
        let sumN = agg "total" Sum "n"
        let meanX = agg "mean_x" Mean "x"
        let resample = BootstrapSpec.create [ sumN; meanX ] 6 7L

        match shape with
        | "kmeans-plane-assignments" -> [ KMeans plane ]
        | "kmeans-plane-centres" ->
            [ KMeans
                  { plane with
                      Output = KMeansOutput.Centres } ]
        | "kmeans-plane-summary-silhouette" ->
            [ KMeans
                  { plane with
                      Restarts = 3
                      Silhouette = true
                      Output = KMeansOutput.Summary } ]
        | "kmeans-grouped-standardised-centres" ->
            [ KMeans
                  { plane with
                      GroupBy = [ "g" ]
                      Features = [ "x", Col "x"; "y", Col "y"; "n", Col "n"; "m", Col "m" ]
                      Standardise = true
                      K = Slot.Lit 2
                      Output = KMeansOutput.Centres } ]
        | "kmeans-profile-decimal-assignments" ->
            [ KMeans
                  { plane with
                      Features = [ "spend", Col "m"; "visits", Col "n" ]
                      Standardise = true
                      K = Slot.Lit 3
                      Restarts = 4
                      Seed = Slot.Lit -9007199254740993L } ]
        | "kmeans-derived-feature-summary" ->
            [ KMeans
                  { plane with
                      Features = [ "r2", Binary(Add, Binary(Mul, Col "x", Col "x"), Binary(Mul, Col "y", Col "y")) ]
                      K = Slot.Lit 2
                      Output = KMeansOutput.Summary } ]
        | "kmeans-coincident-rows" ->
            [ Derive("x", Lit(Float 2.5))
              KMeans
                  { plane with
                      Features = [ "x", Col "x" ]
                      K = Slot.Lit 3 } ]
        | "bootstrap-replicates" ->
            [ Bootstrap
                  { resample with
                      Aggregates = [ sumN; meanX; agg "top" Max "m"; agg "rows" Count "n" ] } ]
        | "bootstrap-grouped-summary" ->
            [ Bootstrap
                  { resample with
                      GroupBy = [ "g" ]
                      Replicates = Slot.Lit 30
                      Level = Some 0.9
                      Output = BootstrapOutput.Summary } ]
        | "bootstrap-cluster-replicates" ->
            [ Bootstrap
                  { resample with
                      Cluster = Some "unit"
                      Replicates = Slot.Lit 5
                      Aggregates = [ sumN; agg "rows" Count "n" ] } ]
        | "bootstrap-decimal-summary" ->
            [ Bootstrap
                  { resample with
                      Replicates = Slot.Lit 20
                      Aggregates = [ agg "spend" Sum "m" ]
                      Level = Some 0.5
                      Output = BootstrapOutput.Summary } ]
        | "kmeans-k-refused" -> [ KMeans { plane with K = Slot.Lit 1 } ]
        | "kmeans-rows-refused" ->
            [ KMeans
                  { plane with
                      GroupBy = [ "g" ]
                      K = Slot.Lit 9 } ]
        | "kmeans-null-feature-refused" ->
            [ KMeans
                  { plane with
                      Features = [ "gap", Col "gap" ] } ]
        | "kmeans-no-features-refused" -> [ KMeans { plane with Features = [] } ]
        | "kmeans-string-feature-refused" ->
            [ KMeans
                  { plane with
                      Features = [ "label", Col "label" ] } ]
        | "bootstrap-zero-replicates-refused" ->
            [ Bootstrap
                  { resample with
                      Replicates = Slot.Lit 0 } ]
        | "bootstrap-null-cluster-refused" -> [ Bootstrap { resample with Cluster = Some "hole" } ]
        | "bootstrap-aggregate-refused" ->
            [ Bootstrap
                  { resample with
                      Aggregates = [ agg "s" Sum "label" ] } ]
        | _ -> [ Bootstrap { resample with Level = Some 1.0 } ]

    /// Every seeded shape's answer over `seededTable`, one line each, as `fitRender` renders the fit
    /// shapes': the node leg prints it under Fable and the suite holds it equal to this host's, line for
    /// line (Phase 621) — every draw, assignment, centre, replicate and interval, byte for byte. Each
    /// line also carries the pipeline's wire string and whether it decodes to the pipeline it encodes,
    /// so the seed's digit-string codec is held on that host too.
    let seededRender () : string =
        seededShapeNames
        |> List.map (fun shape ->
            let pipeline = seededPipelineOf shape
            let wire = DataFrameCodec.encodePipeline pipeline

            shape
            + " "
            + wire
            + (if DataFrameCodec.decodePipeline wire = Ok pipeline then
                   " round-trips "
               else
                   " DOES-NOT-ROUND-TRIP ")
            + (match DataFrame.evalPipeline pipeline seededTable with
               | Ok t -> ColumnCodec.encode (Embedded t)
               | Error e -> "error " + DataFrame.errorString e))
        |> String.concat
            "
"

    /// The weighted table (Phase 617): twelve rows in two groups (`g`, alternating); a float source
    /// `x` in kilograms and a design base `xd` carrying one null; an int `n` and a decimal `m`; and the
    /// weightings — `one`, `equal` (2.5), `span` (`1e-6` to `1e6`), `design` (carrying one null) and
    /// `neg` (one negative weight).
    let weightedTable: Table =
        let rows = 12
        let xs = [| 0.1; 0.2; 0.3; 1.7; -2.9; 4.4 |]
        let spans = [| 1e-6; 1e6; 0.001; 1000.0; 3.0; 1e-3 |]
        let design = [| 1.25; 0.8; 0.0; 2.4; 0.55; 1.9 |]
        let at (a: float[]) i = a[(i / 2 + i % 2 * 3) % 6]

        { Schema =
            [ Field.create "g" StringType
              Field.create "x" FloatType |> Field.withUnit (unitOf "kg")
              Field.create "xd" FloatType
              Field.create "n" IntType
              Field.create "m" DecimalType
              Field.create "one" FloatType
              Field.create "equal" FloatType
              Field.create "span" FloatType
              Field.create "design" FloatType
              Field.create "neg" FloatType ]
          Columns =
            [ KitColumn.create "g" StringType [ for i in 0 .. rows - 1 -> Str(if i % 2 = 0 then "a" else "b") ]
              KitColumn.create "x" FloatType [ for i in 0 .. rows - 1 -> Float(at xs i) ]
              KitColumn.create "xd" FloatType [ for i in 0 .. rows - 1 -> if i = 3 then Null else Float(at xs i) ]
              KitColumn.create "n" IntType [ for i in 0 .. rows - 1 -> Int((i * 5) % 7 - 2) ]
              KitColumn.create "m" DecimalType [ for i in 0 .. rows - 1 -> cents (1250 * (i % 3) + (53 * i) % 17 * 10) ]
              KitColumn.create "one" FloatType [ for _ in 0 .. rows - 1 -> Float 1.0 ]
              KitColumn.create "equal" FloatType [ for _ in 0 .. rows - 1 -> Float 2.5 ]
              KitColumn.create "span" FloatType [ for i in 0 .. rows - 1 -> Float(at spans i) ]
              KitColumn.create
                  "design"
                  FloatType
                  [ for i in 0 .. rows - 1 -> if i = 6 then Null else Float(at design i + 0.05) ]
              KitColumn.create "neg" FloatType [ for i in 0 .. rows - 1 -> Float(if i = 7 then -1.0 else 1.0) ] ] }

    /// The weighted shapes (Phase 617) over `weightedTable`.
    let private weightedPipelineOf (shape: string) : Transform list =
        let weighted name fn ofCol weight : Agg =
            { Name = name
              Fn = fn
              Of = ofCol
              Weight = Some weight }

        let four ofCol weight =
            [ GroupBy(
                  [ "g" ],
                  [ weighted "wsum" WeightedSum ofCol weight
                    weighted "wmean" WeightedMean ofCol weight
                    weighted "wvar" WeightedVariance ofCol weight
                    weighted "neff" EffectiveN ofCol weight ]
              ) ]

        match shape with
        | "weighted-ones" -> four "x" "one"
        | "weighted-equal" -> four "x" "equal"
        | "weighted-span" -> four "x" "span"
        | "weighted-design" -> four "xd" "design"
        | "weighted-int-decimal" ->
            [ GroupBy(
                  [ "g" ],
                  [ weighted "n_mean" WeightedMean "n" "design"
                    weighted "m_mean" WeightedMean "m" "design"
                    weighted "m_var" WeightedVariance "m" "span" ]
              ) ]
        | "weighted-bootstrap-replicates" ->
            [ Bootstrap(BootstrapSpec.create [ weighted "wmean" WeightedMean "x" "design" ] 4 617L) ]
        | "weighted-negative-weight-refused" -> four "x" "neg"
        | "weighted-weight-missing-refused" -> [ GroupBy([ "g" ], [ agg "wsum" WeightedSum "x" ]) ]
        | "weighted-weight-unread-refused" ->
            [ GroupBy(
                  [ "g" ],
                  [ { agg "s" Sum "x" with
                        Weight = Some "one" } ]
              ) ]
        | _ ->
            [ Pivot
                  { Index = [ "g" ]
                    On = "g"
                    Values = "x"
                    Agg = WeightedMean } ]

    let private pipelineOf (k: int) : Transform list =
        match k with
        | 0 -> [ Filter(Binary(Gt, Col "v", Lit(Int 0))) ]
        | 1 -> [ Transform.sortBy [ "g", Asc; "v", Asc ]; Distinct ]
        | 2 -> [ Derive("d", Binary(Add, Col "v", Col "w")) ]
        | 3 -> [ GroupBy([ "g" ], [ agg "s" Sum "v"; agg "n" Count "v"; agg "m" Mean "w" ]) ]
        | 4 -> [ Transform.limit 2 1 ]
        | 5 -> [ Derive("q", Binary(Div, Col "v", Lit(Int 0))) ]
        | 6 -> [ Derive("r", Binary(Div, Col "w", Lit(Float 3.0))) ]
        | _ -> [ Filter(Binary(Gt, Col "nope", Lit(Int 0))) ]

    /// One drawn sample: a three-column table (a tie-heavy string key, an int column carrying
    /// nulls, a float column) and the shape for this iteration. The shape is the iteration index
    /// modulo eight rather than a draw, deliberately: a drawn shape can be missed over sixteen
    /// iterations, and a corpus artefact that silently stopped carrying a shape would leave a host
    /// certifying less than the file claims. The TABLE is drawn, so the eight shapes are exercised
    /// over different data on each pass.
    let private baseSample (iteration: int) (extra: int) (offset: int) : Table * Transform list =
        let rows = extra + 2

        let groupKeys = [| "a"; "b"; "c" |]
        let g = [ for i in 0 .. rows - 1 -> Str groupKeys[i % 3] ]

        let v =
            [ for i in 0 .. rows - 1 ->
                  if (i + offset) % 4 = 0 then
                      Null
                  else
                      Int(i * 3 + offset - 5) ]

        let w = [ for i in 0 .. rows - 1 -> Float(float (i + offset) / 2.0) ]

        let table: Table =
            { Schema =
                [ Field.create "g" StringType
                  Field.create "v" IntType
                  Field.create "w" FloatType ]
              Columns =
                [ KitColumn.create "g" StringType g
                  KitColumn.create "v" IntType v
                  KitColumn.create "w" FloatType w ] }

        table, pipelineOf (iteration % List.length baseShapeNames)

    /// The 64-bit integer table (Phase 895): a tie-heavy string key; a 64-bit integer column `k` whose
    /// values straddle the 32-bit range and pass 2^53, where no double holds them, with a null; and an
    /// int `v`, a float `w` and a decimal `m` beside it. Any three consecutive rows hold a value outside
    /// the 32-bit range.
    let int64Table (rows: int) (offset: int) : Table =
        let keys = [| "a"; "b"; "c" |]

        let ks =
            [| Int64 9007199254740993L
               Int64 -2147483649L
               Int64 2147483648L
               Null
               Int64 9007199254740992L
               Int64 1L
               Int64 -9007199254740993L |]

        { Schema =
            [ Field.create "g" StringType
              Field.create "k" Int64Type
              Field.create "v" IntType
              Field.create "w" FloatType
              Field.create "m" DecimalType ]
          Columns =
            [ KitColumn.create "g" StringType [ for i in 0 .. rows - 1 -> Str keys[i % 3] ]
              KitColumn.create "k" Int64Type [ for i in 0 .. rows - 1 -> ks[(i + offset) % 7] ]
              KitColumn.create "v" IntType [ for i in 0 .. rows - 1 -> Int(i * 3 - offset) ]
              KitColumn.create "w" FloatType [ for i in 0 .. rows - 1 -> Float(float (i + offset) / 4.0) ]
              KitColumn.create "m" DecimalType [ for i in 0 .. rows - 1 -> cents (i * 137 - offset * 25) ] ] }

    let private int64PipelineOf (shape: string) (rows: int) (offset: int) : Transform list =
        let k = Col "k"
        let l (v: int64) = Lit(Int64 v)
        let other = Embedded(int64Table (rows - 1) offset)

        let window name fn ofCol order =
            Window
                { PartitionBy = [ "g" ]
                  OrderBy = order
                  Fn = fn
                  Of = ofCol
                  As = name }

        match shape with
        | "int64-filter" -> [ Filter(Binary(Ge, k, l 9007199254740992L)) ]
        | "int64-compare-int" ->
            [ Derive("above", Binary(Gt, k, Lit(Int System.Int32.MaxValue)))
              Derive("eq", Binary(Eq, k, Lit(Int 1))) ]
        | "int64-compare-decimal" -> [ Filter(Binary(Lt, k, Col "m")) ]
        | "int64-derive-int" ->
            [ Derive("sum", Binary(Add, k, Col "v"))
              Derive("diff", Binary(Sub, Col "v", k))
              Derive("prod", Binary(Mul, k, Lit(Int -2)))
              Derive("rem", Binary(Mod, k, Lit(Int 7))) ]
        | "int64-derive-decimal" -> [ Derive("t", Binary(Add, k, Col "m")); Derive("p", Binary(Mul, k, Col "m")) ]
        | "int64-scalar" ->
            [ Derive("abs", ApplyFn(Abs, [ k ]))
              Derive("round", ApplyFn(Round, [ k ]))
              Derive("pow", ApplyFn(Pow, [ Binary(Mod, k, Lit(Int 1000)); Lit(Int 3) ]))
              Derive("least", ApplyFn(Least, [ k; Lit(Int 0) ]))
              Derive("text", ApplyFn(Concat, [ Lit(Str "#"); k ]))
              Derive(
                  "q",
                  Quotient(
                      k,
                      Lit(Int 3),
                      { Scale = Slot.Lit 2
                        Mode = RoundingMode.HalfEven }
                  )
              ) ]
        | "int64-cast-out" ->
            [ Derive("f", Cast(FloatType, k))
              Derive("d", Cast(DecimalType, k))
              Derive("s", Cast(StringType, k))
              Derive("b", Cast(BoolType, k)) ]
        | "int64-cast-in" ->
            [ Derive("fromInt", Cast(Int64Type, Col "v"))
              Derive("fromFloat", Cast(Int64Type, Col "w"))
              Derive("fromDecimal", Cast(Int64Type, Col "m"))
              Derive("fromText", Cast(Int64Type, Cast(StringType, k))) ]
        | "int64-group-agg" ->
            [ GroupBy(
                  [ "g" ],
                  [ agg "s" Sum "k"
                    agg "lo" Min "k"
                    agg "hi" Max "k"
                    agg "n" Count "k"
                    agg "nd" CountDistinct "k"
                    agg "mean" Mean "k"
                    agg "first" First "k"
                    agg "last" Last "k" ]
              ) ]
        | "int64-group-key" -> [ GroupBy([ "k" ], [ agg "n" Count "g" ]) ]
        | "int64-join" -> [ Join(other, [ "k", "k" ], Inner) ]
        // A 64-bit integer key beside an int key: an int64 equals only an int64, so nothing matches.
        | "int64-join-int" -> [ Join(other, [ "k", "v" ], Left) ]
        | "int64-sort" -> [ Transform.sortBy [ "k", Desc ] ]
        | "int64-distinct" -> [ Project [ "k", "k" ]; Distinct ]
        | "int64-window" ->
            [ window "run" CumulSum "k" [ "v", Asc ]
              window "roll" RollingSum "k" [ "v", Asc ]
              window "mean" RollingMean "k" [ "v", Asc ]
              window "hi" CumulMax "k" [ "v", Asc ]
              window "prev" Lag "k" [ "v", Asc ] ]
        | "int64-window-order" ->
            [ window "rn" RowNumber "k" [ "k", Asc ]
              window "rank" DenseRank "k" [ "k", Desc ] ]
        | "int64-pivot" ->
            [ Pivot
                  { Index = [ "v" ]
                    On = "g"
                    Values = "k"
                    Agg = Sum } ]
        | "int64-unpivot" -> [ Unpivot([ "g" ], [ "k" ]) ]
        | "int64-union" -> [ Union other ]
        | "int64-in-list" -> [ Filter(InList(k, [ l 9007199254740993L; Lit(Int 1); Lit(Decimal "2147483648") ])) ]
        | "int64-float-refused" -> [ Derive("x", Binary(Add, k, Col "w")) ]
        | "int64-div-refused" -> [ Derive("x", Binary(Div, k, Col "v")) ]
        | "int64-sqrt-refused" -> [ Derive("x", ApplyFn(Sqrt, [ k ])) ]
        | "int64-add-overflow-refused" -> [ Derive("x", Binary(Add, k, l System.Int64.MaxValue)) ]
        | "int64-sum-overflow-refused" -> [ Derive("big", l System.Int64.MaxValue); GroupBy([], [ agg "s" Sum "big" ]) ]
        | "int64-window-overflow-refused" ->
            [ Derive("big", l System.Int64.MaxValue)
              window "run" CumulSum "big" [ "v", Asc ] ]
        | "int64-cast-decimal-ends" ->
            [ Derive("least", Cast(Int64Type, Lit(Decimal "-9223372036854775808")))
              Derive("leastFraction", Cast(Int64Type, Lit(Decimal "-9223372036854775808.9")))
              Derive("most", Cast(Int64Type, Lit(Decimal "9223372036854775807")))
              Derive("mostFraction", Cast(Int64Type, Lit(Decimal "9223372036854775807.9"))) ]
        | "int64-cast-decimal-below-overflow-refused" ->
            [ Derive("x", Cast(Int64Type, Lit(Decimal "-9223372036854775809"))) ]
        | "int64-cast-decimal-above-overflow-refused" ->
            [ Derive("x", Cast(Int64Type, Lit(Decimal "9223372036854775808"))) ]
        | "int64-cast-decimal-int-overflow-refused" ->
            [ Derive("x", Cast(IntType, Lit(Decimal "-9223372036854775808"))) ]
        | _ -> [ Derive("x", Cast(IntType, k)) ]

    /// Every 64-bit integer shape's answer over `int64Table 5 0`, one line each, as `seededRender` renders
    /// the seeded shapes': the node leg prints it under Fable, where an `int64` is a BigInt, and the
    /// suite holds it equal to this host's line for line (Phase 895) — every cell, type and refusal. Each
    /// line also carries the pipeline's wire string and whether it decodes to the pipeline it encodes.
    let int64Render () : string =
        let table = int64Table 5 0

        int64ShapeNames @ int64EndShapeNames
        |> List.map (fun shape ->
            let pipeline = int64PipelineOf shape 5 0
            let wire = DataFrameCodec.encodePipeline pipeline

            shape
            + " "
            + wire
            + (if DataFrameCodec.decodePipeline wire = Ok pipeline then
                   " round-trips "
               else
                   " DOES-NOT-ROUND-TRIP ")
            + (match DataFrame.evalPipeline pipeline table with
               | Ok t -> ColumnCodec.encode (Embedded t)
               | Error e -> "error " + DataFrame.errorString e))
        |> String.concat "\n"

    /// A downsampling series (Phase 852): a row id `i`, the ordering `x` of `xType`, the value `y` of `yType`
    /// and the withheld flag `h`.
    let private downsampleSeries
        (xType: ColumnType)
        (xs: Cell list)
        (yType: ColumnType)
        (ys: Cell list)
        (held: Cell list)
        : Table =
        { Schema =
            [ Field.create "i" IntType
              Field.create "x" xType
              Field.create "y" yType
              Field.create "h" BoolType ]
          Columns =
            [ KitColumn.create "i" IntType [ for k in 0 .. xs.Length - 1 -> Int k ]
              KitColumn.create "x" xType xs
              KitColumn.create "y" yType ys
              KitColumn.create "h" BoolType held ] }

    /// A float series over the int ordering `0 .. n - 1`, `nan` marking a null value; `held` names the
    /// withheld rows.
    let private downsampleFloats (ys: float list) (held: int list) : Table =
        downsampleSeries
            IntType
            [ for k in 0 .. ys.Length - 1 -> Int k ]
            FloatType
            (ys |> List.map (fun y -> if System.Double.IsNaN y then Null else Float y))
            [ for k in 0 .. ys.Length - 1 -> Bool(List.contains k held) ]

    /// Ten instants with repeats and fractions (`…01.5Z` is above `…01Z` in time and below it as text).
    let private downsampleInstants: Table =
        downsampleSeries
            (TimestampType TimeUnit.Milliseconds)
            ([ "2026-03-01T00:00:00Z"
               "2026-03-01T00:00:00Z"
               "2026-03-01T00:00:01Z"
               "2026-03-01T00:00:01.5Z"
               "2026-03-01T00:00:01.5Z"
               "2026-03-01T00:00:03Z"
               "2026-03-01T00:00:03Z"
               "2026-03-01T00:00:04Z"
               "2026-03-01T00:00:06Z"
               "2026-03-01T00:00:06.25Z" ]
             |> List.map Timestamp)
            FloatType
            ([ 1.0; 5.0; 2.0; 8.0; -3.0; 4.0; 4.0; 0.0; 7.0; 2.0 ] |> List.map Float)
            (List.replicate 10 (Bool false))

    /// Gaps (rows 3 and 4, a null value; row 9, a null ordering) and withheld rows (6 and 12).
    let private downsampleGaps: Table =
        let ys =
            [ 1.0
              3.0
              2.0
              nan
              nan
              5.0
              9.0
              4.0
              6.0
              2.5
              2.0
              8.0
              1.0
              7.0
              3.0
              6.5 ]

        downsampleSeries
            IntType
            [ for k in 0 .. ys.Length - 1 -> if k = 9 then Null else Int k ]
            FloatType
            (ys |> List.map (fun y -> if System.Double.IsNaN y then Null else Float y))
            [ for k in 0 .. ys.Length - 1 -> Bool(k = 6 || k = 12) ]

    /// A downsampling shape's series and its pipeline (Phase 852).
    let private downsampleSample (shape: string) : Table * Transform list =
        let lttb n = LttbSpec.create "x" "y" n
        let envelope n = EnvelopeBinSpec.create "x" "y" n

        let spike =
            downsampleFloats
                [ for k in 0..19 ->
                      if k = 7 then 100.0
                      elif k = 13 then -50.0
                      else 0.0 ]
                []

        match shape with
        | "lttb-monotone" -> downsampleFloats [ for k in 0..11 -> float (k * k) ] [], [ Lttb(lttb 5) ]
        | "lttb-spike" -> spike, [ Lttb(lttb 6) ]
        | "lttb-tie" -> downsampleFloats [ 0.0; 1.0; -1.0; 0.0; 2.0; -2.0; 0.0 ] [], [ Lttb(lttb 4) ]
        | "lttb-instants" -> downsampleInstants, [ Lttb(lttb 4) ]
        | "lttb-gaps-withheld" -> downsampleGaps, [ Lttb { lttb 6 with Withheld = Some "h" } ]
        | "lttb-within-threshold" -> downsampleFloats [ 3.0; -1.0; 4.0 ] [], [ Lttb(lttb 3) ]
        | "envelope-spike" -> spike, [ EnvelopeBin(envelope 3) ]
        | "envelope-instants" -> downsampleInstants, [ EnvelopeBin(envelope 2) ]
        | "envelope-gaps-withheld" -> downsampleGaps, [ EnvelopeBin { envelope 3 with Withheld = Some "h" } ]
        | "envelope-date-decimal" ->
            downsampleSeries
                DateType
                [ for d in 1..9 -> Date(sprintf "2026-01-%02d" d) ]
                DecimalType
                ([ "1.5"; "0.25"; "7"; "-2"; "3.125"; "3.125"; "0"; "12.5"; "1" ]
                 |> List.map Decimal)
                (List.replicate 9 (Bool false)),
            [ EnvelopeBin(envelope 2) ]
        | "envelope-one-span" ->
            downsampleSeries
                IntType
                (List.replicate 6 (Int 4))
                Int64Type
                ([ 9007199254740993L; -3L; 5L; 9007199254740993L; -3L; 0L ] |> List.map Int64)
                (List.replicate 6 (Bool false)),
            [ EnvelopeBin(envelope 5) ]
        | "lttb-threshold-refused" -> spike, [ Lttb(lttb 2) ]
        | "envelope-buckets-refused" -> spike, [ EnvelopeBin(envelope 0) ]
        | "lttb-decreasing-refused" ->
            downsampleSeries
                IntType
                [ Int 0; Int 5; Null; Int 4 ]
                FloatType
                [ Float 0.0; Float 1.0; Float 2.0; Float 3.0 ]
                (List.replicate 4 (Bool false)),
            [ Lttb(lttb 3) ]
        | _ -> spike, [ EnvelopeBin { envelope 2 with Withheld = Some "y" } ]

    /// A long drawn series for the node leg (Phase 852): `n` rows whose ordering steps by a quarter, a
    /// half or not at all, with values from integer arithmetic alone (so every host builds the same
    /// floats), a gap every 97 rows and a withheld row every 211.
    let downsampleLong (n: int) : Table =
        downsampleSeries
            FloatType
            [ for k in 0 .. n - 1 -> Float(float (k - k / 3) * 0.25) ]
            FloatType
            [ for k in 0 .. n - 1 ->
                  if k % 97 = 50 then
                      Null
                  else
                      Float(float ((k * 7919) % 2003 - 1001) / 8.0 + (if k % 389 = 0 then 5000.0 else 0.0)) ]
            [ for k in 0 .. n - 1 -> Bool(k % 211 = 100) ]

    /// Every downsampling shape's answer, one line each, as `seededRender` renders the seeded shapes'
    /// (Phase 852): the node leg prints it under Fable and the suite holds it equal to this host's, line for
    /// line. Each line also carries the pipeline's wire string and whether it decodes to the pipeline it
    /// encodes. Two more lines carry the ids each step keeps of `downsampleLong 5000`.
    let downsampleRender () : string =
        let shapes =
            downsampleShapeNames
            |> List.map (fun shape ->
                let table, pipeline = downsampleSample shape
                let wire = DataFrameCodec.encodePipeline pipeline

                shape
                + " "
                + wire
                + (if DataFrameCodec.decodePipeline wire = Ok pipeline then
                       " round-trips "
                   else
                       " DOES-NOT-ROUND-TRIP ")
                + (match DataFrame.evalPipeline pipeline table with
                   | Ok t -> ColumnCodec.encode (Embedded t)
                   | Error e -> "error " + DataFrame.errorString e))

        let long = downsampleLong 5000

        let ids (step: Transform) =
            match DataFrame.evalPipeline [ step; Project [ "i", "i" ] ] long with
            | Ok t -> ColumnCodec.encode (Embedded t)
            | Error e -> "error " + DataFrame.errorString e

        shapes
        @ [ "lttb-long "
            + ids (
                Lttb
                    { LttbSpec.create "x" "y" 300 with
                        Withheld = Some "h" }
            )
            "envelope-long "
            + ids (
                EnvelopeBin
                    { EnvelopeBinSpec.create "x" "y" 40 with
                        Withheld = Some "h" }
            ) ]
        |> String.concat "\n"

    /// One drawn sample. The first sixteen iterations are the base shapes above; from there each
    /// takes the next decimal shape (Phase 277) over the decimal table, with three rows or more so
    /// that a present decimal exists for each refusal to meet. Both read the same two draws, so the
    /// base vectors are the bytes they were before the decimal shapes were appended.
    let gen (iteration: int) (rng: ConfRng.T) : (Table * Transform list) * ConfRng.T =
        let extra, r1 = ConfRng.intBelow 4 rng
        let offset, r2 = ConfRng.intBelow 7 r1

        if iteration < baseIterations then
            baseSample iteration extra offset, r2
        else
            let rows = extra + 3
            let shape = shapeOf iteration

            if shape.StartsWith "unit-" then
                (unitTable "m" rows offset, unitPipelineOf shape rows offset), r2
            elif shape.StartsWith "power-" then
                (decimalTable rows offset, powerPipelineOf shape), r2
            elif shape.StartsWith "overflow-" then
                (decimalTable rows offset, overflowPipelineOf shape), r2
            elif shape.StartsWith "ordering-" then
                (decimalTable rows offset, orderingPipelineOf shape), r2
            elif shape.StartsWith "union-" then
                (decimalTable rows offset, unionPipelineOf shape rows), r2
            elif shape.StartsWith "function-" || shape.StartsWith "curve-" then
                (decimalTable rows offset, functionPipelineOf shape), r2
            elif shape.StartsWith "fit-" || shape.StartsWith "predict-" then
                (fitTable, fitPipelineOf shape), r2
            elif shape.StartsWith "kmeans-" || shape.StartsWith "bootstrap-" then
                (seededTable, seededPipelineOf shape), r2
            elif shape.StartsWith "weighted-" then
                (weightedTable, weightedPipelineOf shape), r2
            elif shape.StartsWith "int64-" then
                (int64Table rows offset, int64PipelineOf shape rows offset), r2
            elif shape.StartsWith "lttb-" || shape.StartsWith "envelope-" then
                downsampleSample shape, r2
            else
                (decimalTable rows offset, decimalPipelineOf shape rows offset), r2

    /// The generator in the shape `Conformance.transformLaws` takes — the iteration counter folded
    /// into the state, so the law and the export draw the identical sample.
    let lawGen () : ConfRng.T -> (Table * Transform list) * ConfRng.T =
        let mutable i = -1

        fun rng ->
            i <- i + 1
            gen i rng
