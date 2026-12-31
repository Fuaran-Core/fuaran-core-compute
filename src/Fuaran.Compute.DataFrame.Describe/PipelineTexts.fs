namespace Fuaran.Compute

// ============================================================================
//  The hand-written part of every pipeline card (Phase 623, docs/decisions/D0623.1.md): what each member
//  means, when it applies, how to read what it answers, and what must not be claimed of it. Identity,
//  exactness and the signature's types are derived (PipelineDeclarations); a member's meaning is written
//  here in the declared order. Every behaviour a text states is held by the suite against the evaluator
//  (`PipelineCardTests`), so a text cannot drift from the code without the gate going red.
// ============================================================================

open Fuaran.Compute.Describe

/// A worked example as a text names it: the law vector it is drawn from, by id, and what it shows. The
/// call and the answer are the vector's own (`PipelineExamples`).
type internal ExampleText =
    { Vector: string
      Title: string
      Explanation: string }

/// One card's hand-written part, its examples named by vector.
type internal CardText =
    { Authored: Authored
      Examples: ExampleText list }

module internal PipelineTexts =

    // ---- the builder ---------------------------------------------------------------------------

    let private card (operation: string) (summary: string) (answers: string) (args: (string * string) list) =
        { Authored =
            { Author.card operation summary answers with
                Arguments = args |> List.map (fun (n, m) -> Author.declared n m) }
          Examples = [] }

    let private update (f: Authored -> Authored) (c: CardText) = { c with Authored = f c.Authored }

    let private instead (xs: (string * string) list) =
        update (fun a ->
            { a with
                Applicability =
                    { a.Applicability with
                        Alternatives = xs |> List.map (fun (m, w) -> Author.instead m w) } })

    let private refuses (xs: (string * string * string) list) =
        update (fun a ->
            { a with
                Refusals = xs |> List.map (fun (n, s, r) -> Author.refusal n s r) })

    let private gives (meaning: string) (columns: (string * string) list) =
        update (fun a ->
            { a with
                Outputs =
                    { Author.result meaning columns with
                        Warnings = a.Outputs.Warnings } })

    let private warns (xs: string list) =
        update (fun a ->
            { a with
                Outputs = { a.Outputs with Warnings = xs } })

    let private reads (rules: string list) (say: string list) (never: string list) =
        update (fun a ->
            { a with
                Interpretation = Author.reading rules say never })

    let private shows (blocks: string list) =
        update (fun a ->
            { a with
                Presentation = Author.shown blocks })

    let private seeded (seed: string) =
        update (fun a -> { a with Seed = Some seed })

    let private example (vector: string) (title: string) (explanation: string) (c: CardText) =
        { c with
            Examples =
                c.Examples
                @ [ { Vector = vector
                      Title = title
                      Explanation = explanation } ] }

    // ---- shared phrases ------------------------------------------------------------------------

    let private typeError what =
        "TypeError", what, "Change the step so each column it reads has a type the step admits."

    /// An integer's overflow: a wider type holds it. A float's or a decimal's needs its own remedy
    /// (`overflowWith`): no cast widens a float, and the cast of a decimal past its range is refused.
    let private overflow what =
        "OverflowError", what, "Cast the column to a wider type (float, or int64) before the step."

    let private overflowWith what remedy = "OverflowError", what, remedy

    /// An expression's overflow (Phase 827): an integer past its range, or an exact decimal past the digit
    /// limit, which no wider type holds.
    let private arithmeticOverflow what =
        overflowWith
            what
            "Cast an integer column to a wider type (float, or int64) before the step; bring a decimal to fewer places with a rounding before multiplying or dividing it."

    /// What a step carrying an aggregate advises, whichever of them overflows.
    let private aggregateOverflowRemedy =
        "Cast an integer column to a wider type before the step; multiply a float or a decimal column by one positive factor that brings it into the float range, as the aggregate's own card states."

    let private unbound =
        "UnboundParam",
        "A slot names a parameter the evaluation binds no value to.",
        "Bind the parameter, or write a literal."

    let private unitMismatch =
        "UnitMismatch",
        "Two stated units that are not one unit meet where the step needs one.",
        "Convert one column to the other's unit first."

    let private aggError what =
        "AggError",
        what,
        "Aggregate a column of a type the aggregate reads, correct any decimal text that is not a decimal, and give a weighted aggregate its weight column."

    let private table = [ "table" ]

    // The refusals of what a step carries: each is answered by the evaluator over the suite's sweep
    // (PipelineCardSweep), which fails on a refusal a card leaves out and on one it names in vain.

    let private arityError =
        "ArityError",
        "A function is applied to the wrong number of arguments.",
        "Pass the arguments the function takes."

    let private functionError =
        "FunctionError",
        "A call names a function no define step gives, or its definition is malformed.",
        "Define the function in the pipeline, or correct its definition."

    let private invalidKnots =
        "InvalidKnots",
        "An interpolation's knots are fewer than two, do not strictly increase, or are not finite.",
        "Give at least two finite knots in increasing order."

    let private unpinnedClock =
        "UnpinnedClock",
        "An expression reads the clock (now), and the evaluation pins none.",
        "Pin a clock for the evaluation, or bind the day as a parameter."

    let private unresolved what =
        "UnresolvedSource", what, "Supply the named table."

    /// Every refusal an expression a step carries can answer.
    let private expressionRefusals =
        [ typeError
              "An expression applies an operator or a function to a type it does not take, or a parameter is bound to a value of another type."
          arithmeticOverflow
              "Integer arithmetic in an expression leaves its type's range, an exact decimal answer has more than 4096 digits, or a function it applies overflows."
          arityError
          unbound
          unitMismatch
          functionError
          invalidKnots
          unpinnedClock ]

    /// A slot bound to a parameter of another type.
    let private misbound =
        typeError "A slot is bound to a parameter whose value is of another type."

    /// A downsampling's members (Phase 852, D852.1): its ordering, value and withheld columns, and its count.
    let private downsampleArgs (count: string) (countMeaning: string) =
        [ count, countMeaning
          "withheld", "A bool column whose true marks a withheld row, always kept; a null is not withheld."
          "x", "The ordering column: numeric, a date or a timestamp, never decreasing down the rows."
          "y", "The value column: int, int64, float or decimal." ]

    /// A downsampling's refusals (Phase 852, D852.1): its count below its least, an ordering that
    /// decreases or a value that is not finite; a column of a type it does not read; an unbound slot.
    let private downsampleRefusals (count: string) =
        [ "DownsampleError",
          count
          + ", the ordering decreases down the rows, or an ordering or a value is not finite.",
          "Correct the count, or sort the rows by the ordering first."
          typeError
              "The ordering, value or withheld column has a type the step does not read, or a slot is bound to a value of another type."
          unbound ]

    // ---- the steps ---------------------------------------------------------------------------

    let private transforms: CardText list =
        [ card
              "Transform.filter"
              "Keeps the rows where a predicate is true."
              "Which rows of the table satisfy a condition?"
              [ "pred", "The condition, an expression over the row's columns." ]
          |> refuses expressionRefusals
          |> gives "The rows whose predicate is true, in their input order, with every column." []
          |> reads
              [ "A row is kept only where the predicate is true: false, null, or a value that is not a boolean drops it." ]
              [ "The table keeps only the rows that meet the condition." ]
              [ "That a dropped row was false: a null predicate drops a row too." ]
          |> shows table
          |> example "transform-0-filter" "Keep positive values" "The row whose value is not above zero is dropped."

          card
              "Transform.project"
              "Keeps and renames columns, in the order listed."
              "Which columns go forward, and under what names?"
              [ "columns", "Each pair names an input column and the name it is written under, in output order." ]
          |> refuses [ typeError "An output name is listed twice." ]
          |> gives "Every row, with only the listed columns, renamed and in the listed order." []
          |> reads [ "A column not listed is dropped; a column may be listed under two names." ] [] []
          |> shows table
          |> example "project-rename" "Rename a column" "The listed column is written under its new name."

          card
              "Transform.derive"
              "Adds a column computed from each row, or replaces the column of that name."
              "What is this expression's value on every row?"
              [ "expr", "The expression computed for each row."
                "name", "The column the value is written to; a column of that name is replaced." ]
          |> refuses expressionRefusals
          |> gives "Every row, with the derived column." []
          |> reads
              [ "The column's type is the expression's type; nulls propagate through arithmetic and functions." ]
              [ "The {name} column is computed row by row from the expression." ]
              []
          |> shows table
          |> example "apply-length" "Derive a string's length" "The new column holds each string's length."

          card
              "Transform.groupBy"
              "One row per group of key values, with an aggregate of each group."
              "What is each aggregate of each group?"
              [ "aggs", "The aggregates, each naming its function, the column it reads and its output column."
                "keys", "The key columns; no key makes the whole table one group." ]
          |> refuses
              [ aggError
                    "An aggregate reads a column of a type it does not take, a weighted aggregate has no weight or an invalid one, or another names a weight."
                overflowWith
                    "An aggregate's answer leaves its range: an int32 sum's total, an int64 or float sum's running total, a weighted aggregate's intermediate, or a decimal too large to read as a float."
                    aggregateOverflowRemedy
                typeError "An output column is named twice, or named as a key." ]
          |> gives "One row per group: the key columns, then each aggregate's column." []
          |> reads
              [ "Groups are answered in the order their keys first appear in the input."
                "A null key value forms a group of its own." ]
              [ "Each row of the result summarises one group." ]
              [ "That the groups are sorted: they keep first-appearance order." ]
          |> shows table
          |> example "groupby-sum-float" "Sum per group" "Each group's values are summed into one row."

          card
              "Transform.join"
              "Joins another table to this one on pairs of key columns."
              "Which rows of the two tables match on these keys?"
              [ "how", "The join kind: inner, left, right, outer, semi or anti."
                "on", "The key pairs: a column of this table and the column of the source it equals."
                "source", "The other table." ]
          |> refuses
              [ "UnresolvedSource", "The source names a table the evaluation does not hold.", "Supply the named table."
                "UnitMismatch",
                "A key pair's columns state two different units.",
                "Convert one key to the other's unit first." ]
          |> gives
              "The joined rows: each row of this table with each matching row of the source, in this table's order and then the source's."
              []
          |> reads
              [ "A source column whose name this table already holds is written with the suffix _right, then _right_2 and so on."
                "Keys compare by type and value: a key pair of two different types matches no row, and is not refused." ]
              []
              []
          |> shows table
          |> example
              "join-left"
              "Left join"
              "Every left row is kept; an unmatched one has nulls for the source's columns."

          card
              "Transform.window"
              "Adds a column computed over each row's partition, in an order, without collapsing rows."
              "What is this window function's value for each row?"
              [ "as", "The column the value is written to; it must not name an input column."
                "fn", "The window function."
                "n", "The bucket count of ntile, which requires it; no other function reads it."
                "of", "The column the function reads."
                "orderBy", "The order within a partition: columns, each ascending or descending."
                "partitionBy", "The partition columns; none makes the whole table one partition." ]
          |> refuses
              [ typeError "The output column already exists, or ntile is given fewer than one bucket."
                overflow
                    "An int64 running or rolling total leaves the int64 range, or a decimal one has more than 4096 digits." ]
          |> gives "Every row in its input order, with the window column." []
          |> reads
              [ "A null partition key forms a partition of its own."
                "The window function's own card says what it computes." ]
              []
              []
          |> shows table
          |> example "window-lag" "The previous value" "Each row reads the value of the row before it in its partition."

          card
              "Transform.pivot"
              "Turns long rows into wide ones: one column per value of a column, holding an aggregate."
              "What is the aggregate of each index and each value of the pivot column?"
              [ "agg",
                "The aggregate written into each cell; the weighted aggregates are refused, as a pivot carries no weight."
                "index", "The columns each output row is keyed by."
                "on", "The column whose values become the output columns."
                "values", "The column the aggregate reads." ]
          |> refuses
              [ aggError "The aggregate is a weighted one, or reads a column of a type it does not take."
                overflowWith
                    "A cell's aggregate leaves its range, as the aggregate's own card states."
                    aggregateOverflowRemedy
                typeError
                    "An index column is named twice, or a value of the pivot column, as text, names an index column: an output would be named twice." ]
          |> gives "One row per index value, then one column per value of the pivot column, in ascending order." []
          |> reads
              [ "A row whose pivot value is null contributes to no column."
                "Index rows keep the order their values first appear in." ]
              []
              []
          |> shows table
          |> example "pivot" "Pivot a sum" "Each pivot value becomes a column holding its sum."

          card
              "Transform.unpivot"
              "Turns wide columns into long rows: one row per value column, with its name and value."
              "What are these columns' values, as rows?"
              [ "idVars", "The columns kept on every row."
                "valueVars", "The columns melted into variable and value." ]
          |> refuses [ typeError "The value columns have no common type." ]
          |> gives
              "The id columns, then variable (the melted column's name) and value."
              [ "variable", "The name of the melted column."; "value", "Its value." ]
          |> shows table
          |> example "unpivot" "Unpivot two columns" "Each input row becomes one row per melted column."

          card
              "Transform.sort"
              "Orders the rows by one or more columns."
              "In what order do the rows come by these keys?"
              [ "by", "The keys, each a column and a direction." ]
          |> refuses [ unbound; misbound ]
          |> gives "Every row, reordered." []
          |> reads
              [ "The order is stable: rows with equal keys keep their input order."
                "Nulls come last in both directions; NaN orders above every number." ]
              []
              []
          |> shows table
          |> example "sort-asc-nulls-last" "Ascending sort" "Rows come in ascending order with the null last."

          card "Transform.distinct" "Drops repeated rows." "Which distinct rows does the table hold?" []
          |> gives "Each distinct row once, at the place it first appears." []
          |> shows table
          |> example "distinct" "Distinct rows" "A repeated row is kept once."

          card
              "Transform.limit"
              "Keeps n rows after skipping offset rows."
              "What are the first n rows after the offset?"
              [ "n", "How many rows to keep, from zero."
                "offset", "How many rows to skip first, from zero." ]
          |> refuses [ unbound; misbound ]
          |> gives "At most n rows, in their input order." []
          |> reads [] [ "The table keeps at most {n} rows after skipping {offset}." ] []
          |> shows table
          |> example "transform-4-limit" "Keep the first rows" "The first rows are kept."

          card
              "Transform.union"
              "Appends another table's rows."
              "What are both tables' rows together?"
              [ "source", "The table whose rows are appended; its columns pair with this table's by name." ]
          |> refuses
              [ "JoinError",
                "The two tables' columns do not match by name.",
                "Project both tables to the same column names."
                typeError "A pair of columns has no common type."
                unresolved "The source names a table the evaluation does not hold."
                unitMismatch ]
          |> gives "This table's rows, then the source's; each column typed as both its sides admit." []
          |> reads [ "Repeated rows are kept; compose distinct to drop them." ] [] []
          |> shows table
          |> example "union" "Append rows" "The source's rows follow this table's."

          card
              "Transform.intersect"
              "Keeps the rows that also appear in another table."
              "Which of these rows does the other table also hold?"
              [ "source", "The table compared against." ]
          |> refuses
              [ "JoinError",
                "The two tables' columns do not match by name.",
                "Project both tables to the same column names."
                "UnresolvedSource", "The source names a table the evaluation does not hold.", "Supply the named table."
                unitMismatch ]
          |> gives "Every row of this table that the source holds, as often as this table holds it, in input order." []
          |> shows table
          |> example "transform-32-decimal-intersect" "Rows in both" "Only the rows the source also holds are kept."

          card
              "Transform.except"
              "Drops the rows that appear in another table."
              "Which of these rows does the other table not hold?"
              [ "source", "The table whose rows are removed." ]
          |> refuses
              [ "JoinError",
                "The two tables' columns do not match by name.",
                "Project both tables to the same column names."
                "UnresolvedSource", "The source names a table the evaluation does not hold.", "Supply the named table."
                unitMismatch ]
          |> gives "Every row of this table that the source does not hold at all, in input order." []
          |> shows table
          |> example "transform-33-decimal-except" "Rows not in the other" "Every row the source holds is dropped."

          card
              "Transform.define"
              "Names a function the rest of the pipeline may call; it changes no table."
              "What reusable expression does this pipeline define?"
              [ "body", "The function's expression over its parameters; it reads no column."
                "name", "The function's name, which an invoke expression calls."
                "params", "The parameters, each with an optional default." ]
          |> refuses
              [ "FunctionError",
                "The function is defined twice, names a parameter twice, or its body reads a column; or a call names no definition.",
                "Correct the definition."
                "RecursiveFunction", "Functions call one another in a cycle.", "Break the cycle."
                "ExpansionTooLarge",
                "Expanding the calls would exceed the expansion bound of 512 expression nodes.",
                "Simplify the function or its calls."
                "ArityError", "A call passes the wrong number of arguments.", "Pass the arguments the function takes."
                typeError "A body, once called, applies an operator to a type it does not take."
                arithmeticOverflow
                    "A body, once called, leaves an integer type's range, or its exact decimal answer has more than 4096 digits."
                unbound
                unpinnedClock ]
          |> gives "The input table, unchanged." []
          |> reads [ "Every call is expanded inline before the pipeline runs." ] [] []
          |> shows table
          |> example
              "transform-105-function-nested-defaults"
              "A function with defaults"
              "A defined function is called with and without its defaults."

          card
              "Transform.fit"
              "Fits a regression of a response on predictors, per group: a linear model or a generalised linear model."
              "How does the response depend on the predictors, and how well does the model fit?"
              [ "control", "The iteration bound and tolerance of an iterative fit."
                "family", "The response's distribution family."
                "groupBy", "The group columns; one model is fitted per group."
                "intercept", "Whether the model has an intercept."
                "link", "The link between the linear predictor and the mean; the pair must be admitted."
                "offset", "An expression added to the linear predictor with a fixed coefficient of one."
                "output", "The table answered: coefficients, summary, fitted or residuals."
                "power",
                "The tweedie family's power, which that family requires; it lies at or below zero, or at or above one."
                "predictors", "The predictor terms, each a name and an expression."
                "response", "The response column."
                "ridge", "A ridge penalty, under the gaussian family and identity link only; omitted, no penalty."
                "stdErrors", "The standard errors: classical by default, or a sandwich variant hc0 to hc3."
                "theta", "The negative binomial family's fixed theta, strictly positive; omitted, theta is estimated."
                "weights", "A column of non-negative case weights." ]
          |> refuses (
              [ "UnsupportedFit", "The family and link are not an admitted pair.", "Choose a link the family admits."
                "FitError",
                "The spec cannot be fitted as written, a row is refused, or an iterative fit did not converge.",
                "Correct the spec or the data, or raise the iteration bound."
                overflowWith
                    "A fitted mean leaves its range (a separation), or an expression's integer arithmetic does."
                    "Scale the responses or the predictors towards one, or drop a predictor that separates the responses; where an expression's integer arithmetic overflows, cast its column to a wider type (float, or int64)."
                typeError
                    "A predictor has a type the fit does not code, an expression applies an operator to a type it does not take, or a slot is bound to a value of another type." ]
              @ [ arityError
                  unbound
                  unitMismatch
                  functionError
                  invalidKnots
                  unpinnedClock ]
          )
          |> gives
              "The output table: per group, the coefficients, a one-row summary, or the input rows with a fitted or residual column."
              [ "term", "In coefficients: the term's name."
                "estimate", "In coefficients: the coefficient."
                "std_error", "In coefficients: its standard error."
                "t", "In coefficients: the estimate over its standard error."
                "fitted", "In fitted: the fitted mean of the row."
                "residual", "In residuals: the response minus the fitted mean." ]
          |> reads
              [ "Standard errors are classical unless stdErrors names a sandwich variant."
                "One model per group; groups do not share coefficients." ]
              []
              [ "That standard errors are heteroskedasticity-consistent by default: the default is classical."
                "That a coefficient is causal." ]
          |> shows table
          |> example "transform-118-fit-grouped-summary" "A grouped fit's summary" "One summary row per group."

          card
              "Transform.predict"
              "Scores rows against a fitted model: the model refitted from its training rows, or read from a coefficients table."
              "What does the model predict for each row, and how uncertain is it?"
              [ "fit", "The fit's members, as the fit step writes them."
                "interval",
                "An optional interval: confidence or prediction, at a level; stated under the gaussian family only."
                "model", "Where the model comes from: refitted from a training source, or a coefficients table."
                "scale", "The scale of the prediction: link or response." ]
          |> refuses (
              [ "FitError",
                "The model cannot be refitted, or an interval is asked of a family but gaussian.",
                "Correct the model's spec or its training rows, or drop the interval."
                unresolved "The model's source names a table the evaluation does not hold."
                "UnsupportedFit",
                "The model's family and link are not an admitted pair.",
                "Choose a link the family admits." ]
              @ expressionRefusals
          )
          |> gives
              "Every row, with the prediction and its standard errors, and the interval's bounds when one is asked."
              [ "predicted", "The prediction on the chosen scale."
                "se_fit", "The standard error of the fitted mean."
                "se_pred", "The standard error of a new observation."
                "lower", "The interval's lower bound, when an interval is asked."
                "upper", "The interval's upper bound, when an interval is asked." ]
          |> reads [ "A refitted model is the fit step's own, bit for bit." ] [] []
          |> shows table
          |> example
              "transform-144-predict-coefficients"
              "Predict from coefficients"
              "Rows are scored from a coefficients table."

          card
              "Transform.kmeans"
              "Clusters rows by k-means, per group, seeded and replayable."
              "Which rows group together on these features?"
              [ "features", "The numeric features, each a name and an expression."
                "groupBy", "The group columns; each group is clustered alone."
                "k", "The number of clusters, at least two."
                "maxIterations", "The bound on assignment passes, at least one."
                "output", "The table answered: assignments, centres or summary."
                "restarts", "How many seedings are run; the lowest within-cluster sum of squares is answered."
                "seed",
                "The seed, a signed sixty-four-bit integer; the same seed, pipeline and data answer the same clusters. The pipeline writes it as decimal digits; a tool call's JSON number is exact only to two to the fifty-third."
                "silhouette", "Whether the summary states the mean silhouette."
                "standardise", "Whether each feature is centred and scaled within its group first." ]
          |> seeded "seed"
          |> refuses
              [ "KMeansError",
                "k is below two, a bound is below one, a feature is null or named twice, or a group has fewer rows than k.",
                "Correct the spec, or filter the rows."
                typeError
                    "A feature has a type the clustering does not read, an expression applies an operator to a type it does not take, or a slot is bound to a value of another type."
                arithmeticOverflow
                    "A feature's integer arithmetic leaves its type's range, or its exact decimal answer has more than 4096 digits."
                arityError
                unbound
                unitMismatch
                functionError
                invalidKnots
                unpinnedClock ]
          |> gives
              "The output table: the rows with their cluster, each cluster's centre, or one summary row per group."
              [ "cluster", "The cluster, numbered from one in the order clusters were seeded."
                "withinSS",
                "The within-cluster sum of squares; infinity where it is past the float range, though the clusters and centres are answered." ]
          |> reads
              [ "A cluster number is a label: it states no order of size or position."
                "Standardising and clustering run in float arithmetic. Where either leaves the float range (a total, a distance or a centre past the largest float, or a squared difference below the least normal one with the values below one half), it is run again over the values multiplied by one power of two that brings the largest into [1/2, 1), which moves no comparison and no draw; the centres are scaled back exactly and the sums of squares by the factor's square."
                "A within-cluster sum of squares truly past the float range answers infinity; the assignment and the centres beside it are still answered." ]
              [ "The clusters replay exactly from the same seed and data." ]
              [ "That a cluster number means the same thing under another seed." ]
          |> shows table
          |> example
              "transform-181-kmeans-plane-assignments"
              "Cluster assignments"
              "Each row is labelled with its cluster."

          card
              "Transform.bootstrap"
              "Resamples rows with replacement, per group and replicate, seeded and replayable, and aggregates each replicate."
              "How variable are these aggregates under resampling?"
              [ "aggregates", "The aggregates evaluated on every replicate."
                "cluster", "A column whose values are resampled as whole clusters, in place of rows."
                "groupBy", "The group columns; each group is resampled alone."
                "level",
                "The interval level of the summary; strictly between zero and one (both refused). Omitted, no interval."
                "output", "The table answered: every replicate, or a summary."
                "replicates", "The number of replicates, at least one."
                "seed",
                "The seed, a signed sixty-four-bit integer; the same seed, pipeline and data answer the same replicates. The pipeline writes it as decimal digits; a tool call's JSON number is exact only to two to the fifty-third." ]
          |> seeded "seed"
          |> refuses
              [ "BootstrapError",
                "No replicate, no aggregate, a level outside the open interval, a null cluster value, or a replicate whose aggregate is null or not finite.",
                "Correct the spec, or filter the rows."
                typeError
                    "An aggregate answers a type a summary does not state (only int32, float and decimal), or a slot is bound to a value of another type."
                aggError "An aggregate reads a column of a type it does not take, or a weight it may not."
                overflowWith
                    "An aggregate's answer leaves its range, as the aggregate's own card states."
                    aggregateOverflowRemedy
                unbound ]
          |> gives
              "The replicates (one row per group and replicate) or the summary (one row per group and aggregate)."
              [ "replicate", "In replicates: the replicate, numbered from one."
                "aggregate", "In summary: the aggregate's name."
                "estimate", "In summary: the aggregate over the group's own rows."
                "std_error", "In summary: the population standard deviation of the replicates."
                "lower", "In summary, with a level: the replicates' quantile at half of one minus the level."
                "upper", "In summary, with a level: the matching upper quantile." ]
          |> reads
              [ "The standard error is the population standard deviation of the replicate values."
                "Interval bounds are quantiles of the replicates (Hyndman and Fan type seven)." ]
              [ "The resamples replay exactly from the same seed and data." ]
              [ "That the interval is a confidence interval with exact coverage." ]
          |> shows table
          |> example
              "transform-189-bootstrap-grouped-summary"
              "A grouped summary"
              "Each group's aggregate with its bootstrap standard error."

          card
              "Transform.lttb"
              "Reduces an ordered series to about threshold of its rows by largest-triangle-three-buckets, keeping each kept row whole."
              "Which rows draw this series' shape in fewer points?"
              (downsampleArgs
                  "threshold"
                  "How many rows the reduction aims at, at least three; a series no longer is kept whole.")
          |> refuses (downsampleRefusals "The threshold is below three")
          |> gives "Some of the input rows, whole and in input order." []
          |> reads
              [ "The first and last row of each run of points are kept; each bucket between them keeps the row making the largest triangle with the row kept before it and the next bucket's mean, the earliest on a tie."
                "A run of points between gaps or withheld rows takes its share of the threshold, at least three, and is reduced alone."
                "The first row of each run of gap rows, and every withheld row, is kept." ]
              [ "The table keeps about {threshold} of its rows." ]
              [ "That a kept row is an average or an interpolation: every kept row is an input row." ]
          |> shows table
          |> example
              "transform-239-lttb-spike"
              "A spike and a trough kept"
              "The ends, the spike and the trough are among the kept rows."

          card
              "Transform.envelopeBin"
              "Reduces an ordered series to the first, least, greatest and last row of each of buckets equal spans of its ordering."
              "Which rows keep this series' band, its spikes and troughs, in fewer points?"
              (downsampleArgs "buckets" "How many equal spans the ordering's range is cut into, at least one.")
          |> refuses (downsampleRefusals "The bucket count is below one")
          |> gives "Some of the input rows, whole and in input order." []
          |> reads
              [ "Each span keeps its first row, the earliest of its least values, the earliest of its greatest and its last row."
                "A run of points between gaps or withheld rows is binned alone, over the one set of spans."
                "The first row of each run of gap rows, and every withheld row, is kept." ]
              [ "The table keeps at most four rows of each of {buckets} spans of the ordering." ]
              [ "That a kept row is an average or an interpolation: every kept row is an input row." ]
          |> shows table
          |> example
              "transform-244-envelope-spike"
              "A spike and a trough kept"
              "Each span keeps its extremes, so the spike and the trough survive." ]

    // ---- the aggregates ----------------------------------------------------------------------

    let private aggArgs =
        [ "name", "The output column the aggregate is written to."
          "of", "The column aggregated." ]

    let private weightedArgs =
        aggArgs
        @ [ "weight", "The column of non-negative weights read beside the values." ]

    let private aggregate (fn: string) (summary: string) (answers: string) (weighted: bool) =
        card (sprintf "AggFn.%s" fn) summary answers (if weighted then weightedArgs else aggArgs)
        |> gives "One value per group of the step that carries the aggregate (groupBy, pivot or bootstrap)." []
        |> shows table

    let private numericOnly =
        aggError
            "The column is not int32, int64, float or decimal, or holds decimal text that is not a decimal; or a weight column is named: this aggregate reads none."

    let private noWeight =
        aggError
            "A weight column is named: this aggregate reads none; or a decimal column holds text that is not a decimal."

    let private pastFloat =
        overflowWith
            "A decimal value lies past the float range, which the float answer cannot read."
            "Multiply the column by one positive decimal factor that brings every value into the float range before the step: the answer is multiplied by the same factor. A cast to float is refused for such a value."

    let private skipsNulls =
        "Nulls are skipped; a group whose values are all null answers null."

    let private weightedReads =
        [ "The answer is a float whatever the column's type."
          "A row whose value is null is skipped with its weight; a group whose weights are all zero answers null."
          "A pivot refuses it: a pivot carries no weight." ]

    /// What every weighted aggregate refuses of its columns, whatever it computes.
    let private weightedColumns =
        "The column is not a number; the aggregate names no weight column; or a weight is negative, not a finite number, or of a type that is not a number. A decimal column, of values or of weights, that holds text which is not a decimal is refused too."

    let private weightedRefusals (overflowWhen: string) (remedy: string) =
        refuses
            [ aggError weightedColumns
              overflowWith
                  (overflowWhen
                   + "; or a value or a weight is a decimal past the float range: both are read as floats.")
                  (remedy + " A cast to float is refused for a decimal past the float range.") ]

    let private aggregates: CardText list =
        [ aggregate "sum" "The total of a group's values." "What do the values add up to in each group?" false
          |> refuses
              [ numericOnly
                overflowWith
                    "An int32 total leaves the int32 range; or an int64 or float group's running total, added in row order, leaves its range (for a float, while every value is finite), though the total itself may be in range; or a decimal group's total has more than 4096 digits."
                    "Cast an int32 column to int64, or an int64 column to decimal, which sums exactly, before the step; multiply a float column by one positive factor that keeps its running total in range, and the total is multiplied by the same factor." ]
          |> reads
              [ skipsNulls
                "An int32 or decimal column sums exactly, and one is refused only where the total itself leaves the int32 range or passes 4096 digits, whatever order the rows are in; NaN propagates."
                "An int64 group is added in row order and refused where the running total leaves the int64 range: the largest int64, 1, -5 is refused, and the largest int64, -5, 1 answers."
                "A float group is added in row order: 1.7e308, 1.7e308, -1.7e308 is refused, though its total is 1.7e308, and 1.7e308, -1.7e308, 1.7e308 answers 1.7e308." ]
              [ "{name} is the total of {of} in each group." ]
              []
          |> example "groupby-sum-float" "Sum a float column" "Each group's values are added."

          aggregate "mean" "The arithmetic mean of a group's values." "What is the average value in each group?" false
          |> refuses [ numericOnly; pastFloat ]
          |> reads
              [ skipsNulls; "The answer is a float; NaN propagates." ]
              [ "{name} is the mean of {of} in each group." ]
              []
          |> example "groupby-mean-float" "Mean per group" "Each group's values are averaged."

          aggregate "min" "The smallest of a group's values." "What is the smallest value in each group?" false
          |> refuses [ noWeight ]
          |> reads
              [ skipsNulls
                "The answer keeps the column's type; strings compare by the pinned order."
                "NaN orders above every number, so it is the minimum only when every present value is NaN." ]
              []
              []
          |> example "groupby-min-max" "Minimum and maximum" "Each group's smallest and largest value."

          aggregate "max" "The largest of a group's values." "What is the largest value in each group?" false
          |> refuses [ noWeight ]
          |> reads
              [ skipsNulls
                "The answer keeps the column's type; strings compare by the pinned order."
                "NaN orders above every number, so a group holding NaN answers NaN." ]
              []
              []
          |> example "groupby-min-max" "Minimum and maximum" "Each group's smallest and largest value."

          aggregate
              "count"
              "The number of a group's values that are not null."
              "How many values does each group hold?"
              false
          |> refuses [ noWeight ]
          |> reads
              [ "Nulls are not counted; NaN is." ]
              [ "{name} counts the values of {of} that are present." ]
              [ "That it counts rows: a null is not counted." ]
          |> example "groupby-count-nonnull" "Count present values" "Nulls are not counted."

          aggregate "median" "The middle of a group's values." "What is the median value in each group?" false
          |> refuses [ numericOnly; pastFloat ]
          |> reads
              [ skipsNulls
                "The answer is a float; with an even count it is the mean of the two middle values." ]
              []
              []
          |> example "groupby-median-stddev" "Median and standard deviation" "The median and the spread of each group."

          aggregate
              "stddev"
              "The population standard deviation of a group's values."
              "How spread out are the values in each group?"
              false
          |> refuses [ numericOnly; pastFloat ]
          |> reads
              [ skipsNulls
                "It divides by the count, not the count less one: the population form."
                "The answer is a float; NaN or an infinity answers NaN."
                "Each deviation from the mean is squared as a float. Where the mean of the squares falls below the normal range (2^-1022, about 2.2e-308), the same formula runs again over the values scaled by a power of two and its answer is scaled back, rounding once: 1e-200 and 3e-200 answer 1e-200, and equal values answer 0."
                "An answer below the least positive float (about 4.9e-324) rounds to it or to zero: 5e-324 and 0 answer 0." ]
              [ "{name} is the population standard deviation of {of}." ]
              [ "That it is the sample standard deviation: it divides by the count." ]
          |> example "groupby-median-stddev" "Median and standard deviation" "The median and the spread of each group."

          aggregate "first" "The value of a group's first row." "What value does each group's first row hold?" false
          |> refuses [ noWeight ]
          |> reads
              [ "The first row in input order, its value null or not; the column's type is kept." ]
              []
              [ "That nulls are skipped: a null first value answers null." ]
          |> example "groupby-first-last" "First and last" "Each group's first and last values."

          aggregate "last" "The value of a group's last row." "What value does each group's last row hold?" false
          |> refuses [ noWeight ]
          |> reads
              [ "The last row in input order, its value null or not; the column's type is kept." ]
              []
              [ "That nulls are skipped: a null last value answers null." ]
          |> example "groupby-first-last" "First and last" "Each group's first and last values."

          aggregate
              "countDistinct"
              "The number of distinct values a group holds, nulls not counted."
              "How many different values does each group hold?"
              false
          |> refuses [ noWeight ]
          |> reads [ "Nulls are not counted; zero and negative zero are one value; NaN counts as a value." ] [] []
          |> example "transform-23-decimal-group-agg" "Distinct values" "Each group's distinct values are counted."

          aggregate
              "weightedSum"
              "The weighted total: each value times its weight, summed."
              "What is the weighted total in each group?"
              true
          |> weightedRefusals
              "A product of a value and its weight, or the running total of the products, leaves the float range while every value is finite"
              "Multiply the values, or the weights, by one positive factor that brings them and their products into the float range before the step: the answer is multiplied by the same factor."
          |> reads weightedReads [] []
          |> example "transform-201-weighted-ones" "Weighted aggregates" "The weighted aggregates over unit weights."

          aggregate
              "weightedMean"
              "The weighted mean: the weighted total over the total weight."
              "What is the weighted average in each group?"
              true
          |> weightedRefusals
              "The total of the products of values and weights leaves the float range while every value is finite, though the mean may be in range: weights of 1e300 over values of 1e10 are refused"
              "Multiply every weight by one positive factor that brings them and the products into the float range before the step: the mean does not depend on it. Where a value itself is past the range, multiply the values by one factor: the mean is multiplied by it."
          |> reads weightedReads [ "{name} is the mean of {of} weighted by the weight column." ] []
          |> example "transform-201-weighted-ones" "Weighted aggregates" "The weighted aggregates over unit weights."

          aggregate
              "weightedVariance"
              "The weighted variance about the weighted mean, over the total weight."
              "How spread out are the values in each group, weighted?"
              true
          |> weightedRefusals
              "An intermediate of its two passes leaves the float range while every value is finite (the total of weights times values, a squared deviation from the weighted mean, a weight times it, or their total), though the variance may be in range: weights of 1e290 over deviations of 1e10 are refused, and the variance is 1e20"
              "Multiply every weight by one positive factor that brings them and the intermediates into the float range before the step: the variance does not depend on it. Where a value itself or a squared deviation is past the range, multiply the values by one factor: the variance is multiplied by its square."
          |> reads
              (weightedReads
               @ [ "It divides by the total weight: the population form, with no degrees-of-freedom correction." ])
              []
              [ "That it is an unbiased sample variance." ]
          |> example "transform-201-weighted-ones" "Weighted aggregates" "The weighted aggregates over unit weights."

          aggregate
              "effectiveN"
              "Kish's effective sample size: the squared total weight over the total of squared weights."
              "How many equally weighted observations are these weights worth?"
              true
          |> refuses
              [ aggError weightedColumns
                ("OverflowError",
                 "A weight is a decimal past the float range: the weights are read as floats.",
                 "Multiply every weight by one positive factor that brings them into the float range before the step: the answer is a ratio, and does not depend on the factor.") ]
          |> reads
              (weightedReads
               @ [ "The values are read for presence only, whatever their size: a decimal past the float range counts as any other value does."
                   "Only the weights of rows whose value is present count, but every row's weight is checked: a bad one beside a null value is refused."
                   "The answer is the total weight squared over the total of the squared weights, each a float. Where the total of the squares falls below the normal range, or the squared total leaves the range, the same fold runs again over the weights scaled by a power of two, which the ratio does not see: two weights of 1e-200, or of 1e300, answer 2." ])
              []
              [ "That it counts rows." ]
          |> example "transform-201-weighted-ones" "Weighted aggregates" "The weighted aggregates over unit weights." ]

    // ---- the window functions ----------------------------------------------------------------

    let private windowFn (fn: string) (summary: string) (answers: string) (args: (string * string) list) =
        card (sprintf "WindowFn.%s" fn) summary answers args
        |> gives "A window step's column: one value per row, over the row's partition in the step's order." []
        |> shows table

    let private windowFns: CardText list =
        [ windowFn
              "rowNumber"
              "The row's position in its partition, from one."
              "What position does each row hold in its partition?"
              []
          |> reads [ "Ties are numbered in input order; the column is an int." ] [] []
          |> example "window-rownumber" "Row numbers" "Each partition's rows are numbered from one."

          windowFn
              "rank"
              "The dense rank: ties share a rank and the next value takes the next one."
              "What dense rank does each row hold?"
              []
          |> reads
              [ "Deprecated in name only: it is denseRank, not SQL's gapped rank." ]
              []
              [ "That it gaps after ties as SQL's rank does." ]
          |> instead
              [ "compute.window-fn.dense-rank", "always: it is the same computation under its explicit name"
                "compute.window-fn.competition-rank", "when ties should leave a gap" ]
          |> example "window-rank" "Dense rank" "Tied rows share a rank and no rank is skipped."

          windowFn "lag" "The previous row's value in the partition." "What value did the row before hold?" []
          |> reads [ "The first row of a partition answers null." ] [] []
          |> example "window-lag" "Previous value" "Each row reads the value before it."

          windowFn "lead" "The next row's value in the partition." "What value does the row after hold?" []
          |> reads [ "The last row of a partition answers null." ] [] []
          |> example "window-lead" "Next value" "Each row reads the value after it."

          windowFn
              "cumulSum"
              "The running total of the partition's values up to the row."
              "What is the running total?"
              []
          |> refuses
              [ overflow
                    "An int64 running total leaves the int64 range at some row, or a decimal one has more than 4096 digits there." ]
          |> reads
              [ "Nulls add nothing, so a row before any present value answers zero; NaN propagates."
                "Over a column that is not a number every row answers zero: no value is added."
                "A float total is added in the partition's order and is not refused where it leaves the float range: it answers infinity, and a total that has left the range stays there (1.7e308, 1.7e308, -1.7e308 answers infinity at the third row, though the total is 1.7e308)."
                "An int64 total is exact and refused where it leaves the int64 range." ]
              []
              [ "That a float total past the range is refused, as sum refuses it." ]
          |> example "window-cumsum" "Running total" "Each row holds the total so far."

          windowFn
              "rollingMean"
              "The mean over the row and the two before it."
              "What is the three-row moving average?"
              []
          |> reads
              [ "Only present values are averaged; a window of nulls answers null."
                "Over a column that is not a number every row answers null."
                "The window's values are added left to right and the total divided by their count. Where that total leaves the float range while every value is finite, the values are added at a quarter and the mean scaled back by four, which rounds as the total over the count does: the answer can be one unit in the last place from the exact mean, as it can within the range. 1.7e308 three times answers 1.6999999999999997e308, one unit below 1.7e308, and 1.7e308, 1.7e308, -1.7e308 answers 1.7e308 / 3."
                "A window holding an infinity or NaN answers as its total does." ]
              []
              [ "That the window is wider than three rows." ]
          |> example "window-rollingmean" "Moving average" "Each row averages itself and the two before."

          windowFn
              "denseRank"
              "The dense rank: ties share a rank and the next value takes the next one."
              "What dense rank does each row hold?"
              []
          |> instead [ "compute.window-fn.competition-rank", "when ties should leave a gap" ]
          |> example "transform-226-int64-window-order" "Dense rank" "Ties share a rank."

          windowFn
              "competitionRank"
              "The competition rank (SQL's rank): ties share the lowest rank and the next value skips past them."
              "What rank does each row hold, ties leaving a gap?"
              []
          |> instead [ "compute.window-fn.dense-rank", "when ties should leave no gap" ]

          windowFn
              "ntile"
              "The bucket of the row when its partition is split into n buckets as evenly as possible."
              "Which of n equal buckets does each row fall in?"
              [ "n", "The number of buckets, at least one." ]
          |> refuses [ typeError "Fewer than one bucket is asked." ]
          |> reads
              [ "The first buckets take one extra row when the rows do not divide evenly; a partition with fewer rows than buckets fills the first ones." ]
              []
              []

          windowFn
              "cumulMax"
              "The running maximum of the partition's values up to the row."
              "What is the largest value so far?"
              []
          |> reads
              [ "Nulls carry the prior value forward; a leading run of nulls answers null; NaN orders above every number." ]
              []
              []
          |> example "transform-225-int64-window" "Running maximum" "Each row holds the largest value so far."

          windowFn
              "cumulMin"
              "The running minimum of the partition's values up to the row."
              "What is the smallest value so far?"
              []
          |> reads [ "Nulls carry the prior value forward; a leading run of nulls answers null." ] [] []

          windowFn "rollingSum" "The total over the row and the two before it." "What is the three-row moving total?" []
          |> refuses
              [ overflow "An int64 window's total leaves the int64 range, or a decimal one has more than 4096 digits." ]
          |> reads
              [ "Only present values are added; a window of nulls answers null."
                "Over a column that is not a number every row answers null."
                "Each window is added afresh, left to right: a float total past the float range answers infinity, not a refusal, and a later window that holds no such value answers its own total."
                "An int64 total is exact and refused where it leaves the int64 range." ]
              []
              [ "That a float total past the range is refused, as sum refuses it." ]
          |> example "transform-225-int64-window" "Moving total" "Each row adds itself and the two before." ]

    // ---- the scalar functions ----------------------------------------------------------------

    let private wrongArity =
        "ArityError",
        "The function is applied to the wrong number of arguments.",
        "Pass the arguments the function takes."

    let private scalar (fn: string) (summary: string) (answers: string) (args: string) =
        card (sprintf "ScalarFn.%s" fn) summary answers [ "args", args ]
        |> refuses [ typeError "An argument has a type the function does not take."; wrongArity ]
        |> gives "An expression's value, one per row, in the derive or filter that applies it." []
        |> shows table

    let private nullIn = "A null argument answers null."

    /// A function of a pure number given a column that states a unit.
    let private dimensioned =
        "UnitMismatch",
        "An argument states a unit, and the function reads a pure number.",
        "Divide by the unit, or convert to a column with no unit, first."

    let private ofOneNumber =
        refuses
            [ typeError "The argument is not an int32 or a float."
              "ArityError", "The function is not applied to one argument.", "Pass one number."
              dimensioned ]

    let private scalars: CardText list =
        [ scalar "abs" "The absolute value." "How far is the number from zero?" "One number."
          |> refuses
              [ typeError "The argument is not a number."
                "ArityError", "The function is not applied to one argument.", "Pass one number."
                overflow "The least int32 or the least int64 has no absolute value in its type." ]
          |> reads
              [ nullIn
                "An integer keeps its type; cast the least int32 to int64, or the least int64 to decimal, first." ]
              []
              []
          |> example "apply-abs" "Absolute value" "Negative values lose their sign."

          scalar
              "round"
              "Rounds to the nearest whole number, halves away from zero."
              "What is the number rounded?"
              "One number."
          |> reads
              [ nullIn
                "Halves round away from zero. An int64 and a decimal round exactly."
                "A float's fraction is read exactly, x - floor(x) (or ceil(x) - x below zero), and compared with one half, so every float answers its nearest whole number: 0.49999999999999994 answers 0 and 4503599627370497 answers itself."
                "Zero and minus zero answer zero; a negative value above minus one half answers minus zero. NaN and the infinities answer themselves." ]
              []
              [ "That halves round to even." ]
          |> example "apply-round" "Round" "Each value is rounded to a whole number."

          scalar
              "floor"
              "The largest whole number not above the value."
              "What is the number rounded down?"
              "One number."
          |> reads [ nullIn ] [] []
          |> example "apply-floor-ceil" "Floor and ceiling" "Values rounded down and up."

          scalar "ceil" "The smallest whole number not below the value." "What is the number rounded up?" "One number."
          |> reads [ nullIn ] [] []
          |> example "apply-floor-ceil" "Floor and ceiling" "Values rounded down and up."

          scalar "length" "The length of a string." "How long is the string?" "One string."
          |> reads [ nullIn ] [] []
          |> example "apply-length" "String length" "Each string's length."

          scalar "lower" "The string in lower case." "What is the string in lower case?" "One string."
          |> reads [ nullIn ] [] []
          |> example "apply-lower-upper" "Lower and upper case" "Strings in either case."

          scalar "upper" "The string in upper case." "What is the string in upper case?" "One string."
          |> reads [ nullIn ] [] []
          |> example "apply-lower-upper" "Lower and upper case" "Strings in either case."

          scalar
              "substr"
              "A substring: from a start counted from zero, of a length."
              "What part of the string lies here?"
              "A string, a start counted from zero, and a length."
          |> refuses
              [ "TypeError",
                "An argument has a type the function does not take, the start or the length is null, or the start or the end falls between the two halves of a character above U+FFFF, such as an emoji.",
                "Pass a string and two int32 numbers, with a start and an end that keep each character whole."
                wrongArity ]
          |> reads
              [ "A null string answers null, whatever the start and the length; a null start or length over one that is not null is refused."
                "The start and the length count UTF-16 units, as length does: a character above U+FFFF is two."
                "A start below zero reads as zero; a range past the end is cut at the end."
                "A cut through a character above U+FFFF is refused, also where the length is zero." ]
              []
              [ "That the start counts from one." ]
          |> example "apply-substr" "Substring" "A part of each string."

          scalar
              "datePart"
              "A part of a date: its year, month or day."
              "What year, month or day does the date fall in?"
              "The part's name (year, month or day), then a date."
          |> refuses
              [ "TypeError",
                "An argument has a type the function does not take, the part's name is null or is not year, month or day, or the date is a text whose part is missing or is not all ASCII digits.",
                "Name year, month or day, and pass a date, or a text that writes it as YYYY-MM-DD."
                wrongArity ]
          |> reads
              [ "A null date answers null, whatever the part; a null part over one that is not null is refused."
                "Over a date that is not null, any part but year, month or day is refused."
                "From a text, the part is the characters where YYYY-MM-DD writes it, and each must be an ASCII digit: a sign or a space is refused."
                "A text is not checked to be a calendar date: the day of 2026-02-31 is 31." ]
              []
              []
          |> example "apply-datepart" "Date part" "Each date's year."

          scalar
              "concat"
              "The arguments' text, joined."
              "What is the text of these values together?"
              "One or more values; a non-string is written as its text."
          |> refuses [ "ArityError", "The function is applied to no argument.", "Pass at least one argument." ]
          |> reads [ nullIn ] [] []
          |> example "transform-216-int64-scalar" "Concatenate" "Values joined as text."

          scalar
              "trim"
              "The string without leading and trailing white space."
              "What is the string, trimmed?"
              "One string."
          |> reads [ nullIn ] [] []

          scalar
              "replace"
              "The string with every occurrence of a text replaced."
              "What is the string with this text replaced?"
              "The string, the text to find, and its replacement."
          |> reads [ nullIn; "An empty text to find leaves the string unchanged." ] [] []

          scalar
              "dateDiffDays"
              "The days from the first date to the second."
              "How many days lie between the two dates?"
              "Two dates: the start, then the end."
          |> reads [ nullIn; "The answer is the second date less the first, in days." ] [] []

          scalar
              "sqrt"
              "The non-negative square root."
              "What is the square root?"
              "One int32 or float; an int64 or a decimal is refused."
          |> reads [ nullIn; "A negative argument answers null; the answer is a float." ] [] []
          |> example
              "transform-233-int64-sqrt-refused"
              "A refused square root"
              "The square root of an int64 is refused."

          scalar
              "least"
              "The smallest of the arguments."
              "Which argument is smallest?"
              "One or more values of comparable types."
          |> refuses
              [ typeError "The arguments have no common type."
                "ArityError", "The function is applied to no argument.", "Pass at least one argument."
                unitMismatch ]
          |> reads
              [ nullIn
                "Each row answers the winning argument's value in its own type; a column's type is the widest of the types its rows' winners have (int32 widens to int64, float or decimal, int64 to decimal)." ]
              []
              []
          |> example "transform-216-int64-scalar" "Least" "The smallest argument."

          scalar
              "greatest"
              "The largest of the arguments."
              "Which argument is largest?"
              "One or more values of comparable types."
          |> refuses
              [ typeError "The arguments have no common type."
                "ArityError", "The function is applied to no argument.", "Pass at least one argument."
                unitMismatch ]
          |> reads
              [ nullIn
                "Each row answers the winning argument's value in its own type; a column's type is the widest of the types its rows' winners have (int32 widens to int64, float or decimal, int64 to decimal)." ]
              []
              []
          |> example "transform-64-unit-greatest-refused" "A refused greatest" "Two different units are refused."

          scalar
              "indexOf"
              "Where a text first occurs in a string, counted from zero."
              "Where does the text first occur?"
              "The string, then the text to find."
          |> reads
              [ nullIn; "Absent answers minus one; an empty text answers zero." ]
              []
              [ "That the position counts from one." ]

          scalar "pow" "A number raised to a power." "What is the base to this power?" "The base, then the exponent."
          |> refuses
              [ typeError
                    "An argument is not a number or is a decimal; an int64 exponent; or an int64 base under an exponent that is not an int32 at or above zero."
                "ArityError", "The function is not applied to two arguments.", "Pass the base and the exponent."
                overflow
                    "An int32 base under an int32 exponent at or above zero leaves the int32 range, or an int64 base under one leaves the int64 range."
                dimensioned ]
          |> reads
              [ nullIn
                "An int32 base under an int32 exponent at or above zero answers an int32, and under a negative one a float."
                "An int64 base under an int32 exponent at or above zero answers an int64, exactly; under a negative or a float exponent it is refused, and so is an int64 exponent under any base: cast to float first."
                "Outside the reals (a negative base to a fractional power, zero to a negative one) answers null." ]
              []
              []
          |> example "transform-75-power-float-exponent" "A fractional power" "A float exponent."

          scalar
              "exp"
              "e raised to the value."
              "What is e to this power?"
              "One int32 or float; an int64 or a decimal is refused."
          |> ofOneNumber
          |> reads
              [ nullIn
                "Overflow answers infinity and underflow zero; the answer is a float." ]
              []
              []
          |> example "transform-76-power-exp" "Exponential" "e to each value."

          scalar
              "ln"
              "The natural logarithm."
              "What is the natural logarithm?"
              "One int32 or float; an int64 or a decimal is refused."
          |> ofOneNumber
          |> reads [ nullIn; "Zero and below answer null; the answer is a float." ] [] []
          |> example "transform-77-power-ln-log10" "Logarithms" "Natural and base-ten logarithms."

          scalar
              "log10"
              "The base-ten logarithm."
              "What is the base-ten logarithm?"
              "One int32 or float; an int64 or a decimal is refused."
          |> ofOneNumber
          |> reads [ nullIn; "Zero and below answer null; the answer is a float." ] [] []
          |> example "transform-77-power-ln-log10" "Logarithms" "Natural and base-ten logarithms."

          scalar
              "dateTrunc"
              "The first day of the year, quarter, month, week or day that holds a date."
              "When did this date's period begin?"
              "The unit (year, quarter, month, week or day), then a date or an instant."
          |> refuses
              [ typeError "The unit is null or is not one of the five, or the value is neither a date nor an instant."
                "ArityError", "The function is not applied to two arguments.", "Pass the unit and the date."
                overflowWith
                    "The week of the first two days a date holds begins before them."
                    "Truncate to the month, quarter or year, or filter those two days (0000-01-01 and 0000-01-02) out." ]
          |> reads
              [ "A null date or instant answers null, whatever the unit; a null unit over one that is not null is refused."
                "A week begins on the Monday on or before the day; an instant is read as its UTC day." ]
              []
              [] ]

    // ---- the fit families and links ----------------------------------------------------------

    /// A fitted mean or linear predictor past the float range.
    let private fitOverflow =
        overflowWith
            "A fitted mean, a linear predictor or a coefficient leaves the float range: under a separation, or over responses or predictors near either end of the range (counts of zero over predictors near 1e99 under the log link, responses of 5e-324 over predictors near 1e-101 under the identity link)."
            "Scale the responses or the predictors towards one, or drop a predictor that separates the responses."

    let private family (token: string) (summary: string) (args: (string * string) list) =
        card (sprintf "FitFamily.%s" token) summary "Which distribution does the response follow?" args
        |> refuses
            [ "UnsupportedFit", "The family is fitted under a link it does not admit.", "Choose an admitted link."
              "FitError",
              "A fit under the family does not converge, a response lies outside the family's domain, or the family's parameter is outside its range.",
              "Fit a response the family reads, or correct its parameter."
              fitOverflow ]
        |> gives "A fit step's tables, under this family." []
        |> shows table

    let private families: CardText list =
        [ family "gaussian" "The normal family: constant variance; under the identity link, ordinary least squares." []
          |> example "transform-118-fit-grouped-summary" "A gaussian fit" "Ordinary least squares per group."
          family
              "poisson"
              "The Poisson family for counts: the variance equals the mean, the dispersion fixed at one."
              []
          |> example "transform-131-fit-poisson-summary" "A Poisson fit" "A count response under the log link."
          family "gamma" "The gamma family for positive responses: the variance grows with the square of the mean." []
          |> example "transform-170-fit-gamma-inverse" "A gamma fit" "A positive response under the inverse link."
          family
              "tweedie"
              "The Tweedie family of a power: the variance grows with the mean to that power."
              [ "power",
                "The variance power: at or below zero, or at or above one; a power strictly between zero and one, or not finite, is refused." ]
          |> example "transform-151-fit-tweedie" "A Tweedie fit" "A Tweedie response under the log link."
          family
              "quasiPoisson"
              "The quasi-Poisson family: Poisson's mean and variance shape, the dispersion estimated."
              []
          |> example "transform-150-fit-quasipoisson-summary" "A quasi-Poisson fit" "Counts with estimated dispersion."
          family "binomial" "The binomial family for proportions between zero and one, the dispersion fixed at one." []
          |> example
              "transform-167-fit-binomial-proportion"
              "A binomial fit"
              "A proportion response under the logit link."
          family "quasiBinomial" "The quasi-binomial family: the binomial's shape, the dispersion estimated." []
          |> example
              "transform-166-fit-quasibinomial-summary"
              "A quasi-binomial fit"
              "Proportions with estimated dispersion."
          family
              "inverseGaussian"
              "The inverse Gaussian family for positive responses: the variance grows with the cube of the mean."
              []
          |> example
              "transform-171-fit-inverse-gaussian-summary"
              "An inverse Gaussian fit"
              "Under the inverse-square link."
          family
              "negativeBinomial"
              "The negative binomial family for overdispersed counts: the variance is the mean plus its square over theta."
              [ "theta",
                "A fixed theta, strictly positive (zero is refused); omitted, theta is estimated with the coefficients." ]
          |> example
              "transform-174-fit-negbin-summary"
              "A negative binomial fit"
              "Theta estimated beside the coefficients."
          |> warns
              [ "With theta estimated, theta's step reads three sums per count: below 2^10 one term per unit, and from 2^10 sixteen terms and then a closed form, each sum within 20 units of 2^-53 of its exact value. The work a count costs is bounded, so a fit answers, or is refused by name, in bounded time at any count."
                "That bound is on the sums, not on the fit: theta and the coefficients are fixed only to the iteration's stopping rules, and the coefficients stop on a relative change of the deviance, so they hold to about the square root of its tolerance."
                "At large counts a fit can be refused FitError (not converged), with theta fixed or estimated: from counts near 1e7, sooner at a small theta, and not steadily, so a larger count may answer where a smaller one is refused (eight counts near 1e7 are refused at theta 2 and answer at theta 50, and near 3e7 answer at theta 2). Where the mean leaves the float range, near 1e300, the fit is refused OverflowError." ] ]

    let private link (token: string) (summary: string) =
        card (sprintf "FitLink.%s" token) summary "How does the linear predictor map to the mean?" []
        |> refuses
            [ "UnsupportedFit",
              "The link is fitted under a family that does not admit it.",
              "Choose a family that admits the link."
              "FitError",
              "A fit under the link does not converge, or a fitted mean leaves what the link and family admit.",
              "Fit a response the pair reads, or raise the iteration bound."
              fitOverflow ]
        |> gives "A fit step's tables, under this link." []
        |> shows table

    let private links: CardText list =
        [ link "identity" "The mean is the linear predictor."
          |> example "transform-118-fit-grouped-summary" "The identity link" "A gaussian fit under the identity link."
          link "log" "The log of the mean is the linear predictor."
          |> example "transform-131-fit-poisson-summary" "The log link" "A Poisson fit under the log link."
          link "logit" "The log-odds of the mean is the linear predictor."
          |> example "transform-167-fit-binomial-proportion" "The logit link" "A binomial fit under the logit link."
          link "probit" "The standard normal quantile of the mean is the linear predictor."
          |> example "transform-164-fit-probit-summary" "The probit link" "A binomial fit under the probit link."
          link "cloglog" "The complementary log-log of the mean is the linear predictor."
          |> example
              "transform-165-fit-cloglog-fitted"
              "The cloglog link"
              "A binomial fit under the complementary log-log link."
          link "inverse" "The reciprocal of the mean is the linear predictor."
          |> example "transform-170-fit-gamma-inverse" "The inverse link" "A gamma fit under the inverse link."
          link "inverseSquare" "The reciprocal of the squared mean is the linear predictor."
          |> example "transform-171-fit-inverse-gaussian-summary" "The inverse-square link" "An inverse Gaussian fit."
          link "sqrt" "The square root of the mean is the linear predictor."
          |> example
              "transform-169-fit-poisson-sqrt-summary"
              "The square-root link"
              "A Poisson fit under the square-root link." ]

    /// Every card's text, in the roster's order.
    let all: CardText list =
        transforms @ aggregates @ windowFns @ scalars @ families @ links
