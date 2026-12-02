module Fuaran.Compute.Tests.ScalingTests

// ---------------------------------------------------------------------------
//  Phase 206 — the wall-clock scaling gate, beside the footprint laws.
//
//  The footprint instrument (Phase 117) counts what a refresh RE-EVALUATES and
//  is correct about it; it does not track time, so an evaluator could evaluate
//  one row expression out of ten thousand and still be slower than the full
//  evaluation it replaces. It was. `toFrame` read the frame by calling
//  `Column.cell i c` per row per column over a linked list, so every cell read
//  walked the list from the head and the evaluator was QUADRATIC in the row
//  count; `Delta.diff` and the refresh reached the same pattern through their
//  own per-row readers.
//
//  What this family asserts is a RATIO between two sizes measured in one
//  process on one machine, never an absolute time. Core owns no clock (GP6) and
//  an absolute threshold is a flaky test that eventually fails on a slow runner
//  for no reason a reader can act on; a ratio is a statement about the SHAPE of
//  the cost curve, and a quadratic cannot meet it on any machine while a linear
//  pass meets it comfortably on every one. Twenty times the rows: linear costs
//  about twenty times the time, quadratic about four hundred.
//
//  The bound is deliberately loose — five times the linear expectation, which
//  clears the n-log-n shapes the seam's keyed maps really have and still refuses
//  a quadratic by a factor of four. A gate that is occasionally red for no
//  reason is one people learn to re-run, which is worth more than tightness.
//
//  The last case is the claim the incremental seam exists to make and the one
//  the footprint could never state: with one row of twenty thousand edited, a
//  RESTRICTED refresh finishes sooner than the full evaluation it replaces.
//
//  Phase 206 could assert that only for a pipeline whose row expression COSTS
//  something, and recorded the qualification as a finding: with a single
//  comparison the seam's own per-source-row bookkeeping outweighed the expression
//  it avoided, so the refresh LOST, and 207 and 202 each re-measured the same
//  answer one verb along. Phase 208 removed that bookkeeping and the
//  one-comparison case is asserted here too, on all three pipelines. The pre-208
//  figures are kept in each case's comment: they are what the assertion would
//  have scored, which is the only evidence that it discriminates.
//
//  Phase 265 made the full evaluation of the group-by pipelines about twice as
//  fast, and two of those one-comparison cases (the plain grouping and the group
//  tail) became a bounded LOSS rather than a win, under a loss bound that
//  Phases 269 and 270 raised again. The costly-expression cases still assert
//  the win.
//
//  Phase 272 added the table-fed caller's other half: `Delta.diff`, which such
//  a caller runs before every refresh and which cost up to thirty-six times the
//  evaluation it fed. It is held against its own floor (the keying of both
//  tables). Phase 274 rewrote the refresh's bookkeeping over columns and holds
//  the whole tick — diff plus refresh — within `tickBound` of the full
//  evaluation, which retired both loss bounds.
//
//  Phase 439 gave the two corpus tick cases a second arm, and it is the one
//  place this family reads a recorded figure rather than a ratio taken in one
//  run: a tick passes when it is within `tickBound` of the full evaluation OR
//  within `tickBaselineFactor` of its own recorded pre-423 cost
//  (`tickBaselines`, one table per CPU architecture, in calibration units so
//  it scales with the machine as the floor does). A ratio alone failed when the
//  FULL evaluation got faster (Phase 423 made it 2 to 5 times cheaper and the
//  tick, already cheaper than before, read red); the recorded arm is what makes
//  the bound fail only when the TICK gets dearer.
// ---------------------------------------------------------------------------

open System.Diagnostics
open Expecto
open Fuaran.Core
open Fuaran.Compute
open Fuaran.Compute.Tests

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok, got Error %A" e

let private idw = RowIdentity.byColumn "id"

/// The small size and the large one. Twenty times the rows rather than ten, measured: at ten the
/// PRE-FIX reference evaluator scored 31.18 against a bound of 30, because at a thousand rows the
/// quadratic term has not yet swamped the fixed costs — a four-per-cent red is not a discriminator,
/// it is a coin toss on a different machine. At twenty the quadratic signature is unmistakable
/// (a pure quadratic scores four hundred) and a linear pass still lands near twenty.
let private small = 1_000
let private large = 20_000

let private sizeRatio = float large / float small

/// Twenty times the rows may cost at most FIVE times the linear expectation.
///
/// The number is measured rather than chosen, and the measurement is the reason it is not tighter.
/// The cheapest honest shape here is NOT linear: the grouping and the delta key rows through
/// persistent maps over string and string-list keys, so they are n log n with a comparison whose own
/// cost grows, on top of cache behaviour that gets worse with the working set. Post-206 the three
/// cases landed at roughly 34, 52 and 44 against a linear expectation of 20.
///
/// **Phase 208 moved them UP rather than down, and the direction is worth understanding before
/// anyone reads it as a regression.** Measured after: 28, 49 and 56, with the top-N at 42 and the
/// group tail at 51. Each of these cases times prime + diff + refresh, and what 208 made cheaper is
/// the refresh's FIXED per-row bookkeeping — which is proportionally a larger share of the 1,000-row
/// leg than of the 20,000-row one, so removing it lowers both legs and RAISES their ratio. A ratio
/// is a shape, not a cost: the absolute figures all fell (the refresh-versus-full cases below record
/// by how much). The headroom to the bound of 100 is what has narrowed, which is the thing to watch
/// if a later phase improves the small leg again.
///
/// So the bound sits at 100: about twice the worst legitimate shape, and four times below the
/// quadratic (400) the family exists to refuse, which the PRE-FIX code scored at 163, 413 and 440.
/// Both margins matter and they pull against each other; a false red costs a re-run and
/// teaches people to re-run gates, which is dearer than the false green this could admit — and a
/// false green here would need a quadratic to score under a hundred, which nothing measured does.
let private ratioBound = 5.0 * sizeRatio

/// Phase 274 — what a table-fed caller's tick (`Delta.diff` of the prior source against the new one,
/// then the refresh) may cost against the full evaluation of the new source it replaces: one and a
/// half times, at every size this family measures.
///
/// It replaces two loss bounds, and neither survives as a threshold of its own. `cheapRefreshLossBound`
/// (Phase 265 at three, raised to four at Phase 270) and `topNRefreshLossBound` (Phase 269, five) held
/// the REFRESH of the one-comparison pipelines within a stated loss to the full evaluation, and were
/// raised each time the evaluator got faster and the refresh did not, because the refresh walked one
/// `Work` record per source row, copied a row per `Derive` and transposed the source in and the result
/// out. Phase 274 rewrote that bookkeeping over columns, and a tick is the refresh plus the diff, so a
/// tick within 1.5 is a refresh within 1.5 — a tighter statement than either bound made, and one that
/// no longer moves with the evaluator: it asks the incremental seam to cost no more than re-running,
/// which is the seam's whole claim.
///
/// Measured on the pre-phase tree, in this family's Debug build: red at every size (see the case).
/// After it the family reads about 1.0 at 20,000 rows. The Release tables for every Phase 262
/// corpus node, on .NET and on node, are in docs/incremental-evaluation.md ("Columnar refresh
/// bookkeeping"); they say where the bound is NOT met in a Release build on .NET, and why that is the
/// diff's keying floor rather than the refresh. That finding is the operator's to decide, not this
/// number's to absorb: do not raise it.
///
/// Phase 283 keyed the diff by the typed id, and the bound is now met on every corpus node in both
/// builds; the clock leg holds all ten at it ("the table-fed tick on every corpus node").
///
/// Operator ruling 2026-09-28: the clock leg runs a RELEASE build, and there the bound is 1.6, not
/// 1.5. Release readings on a machine another gate was loading reached 1.53 (`filter > sort > limit`
/// at 1,000 rows, driver run) and 1.55 / 1.56 (`lines` at 20,000, `window CumulSum` at 1,000, Phase
/// 284's first gate), red on all three attempts in the second case; quiet Release runs read at or
/// under 1.3. The seam's target is still 1.5. What absorbs machine load belongs to the clock leg, not
/// to this number (Phase 285's calibration).
///
/// Operator ruling 2026-10-02: the condition is `tick <= tickBound * full + tickFloorMs ()`. The
/// ratio bounds the tick's PER-ROW cost; `tickFloorMs` (below) bounds its PER-CALL cost, which no
/// optimisation can drive to zero. A ratio alone tends to an allowance of nothing as the full
/// evaluation gets faster, while a one-row tick always pays a call's worth of fixed work (the diff's
/// setup, the refresh's step walk), so every speed-up of the evaluator tightened the bound on the
/// seam until a fixed cost failed it. The ruling came when Phase 327 halved the full evaluation's
/// boundary cost and the tick, which never crosses that boundary, did not move. The floor is under
/// three percent of the allowance at 100,000 rows, so the ratio still decides there. Any further
/// move of either number is the operator's act.
///
/// Operator ruling 2026-10-04 (Phase 371): `full` is the evaluation at ONE thread (`oneThread`,
/// below), so the bound compares like with like; neither number moved.
let private tickBound = 1.6

/// Phase 327 — the per-call floor of the tick condition, in units of the clock leg's calibration
/// baseline (`Calibration.baselineMs`), so it scales with the machine as the saturation factor does.
/// Measured, not chosen: the one-row tick of every corpus node and every `Scaling` tick pipeline at
/// 10 rows, where the per-row work is ten rows' worth and what remains is the call, Release, three
/// runs on an i7-8650U (baseline 5.2 to 5.7 ms). The worst reading was 0.0157 units (the group tail,
/// 0.085 ms); the next 0.0140 (`filter > groupBy`, 0.072 ms); every corpus node read at most 0.0110.
/// At 100 rows the join, the pivot and `window CumulSum` already grow with the row count (0.025 to
/// 0.043 units, four to six times their 10-row tick), which is per-row cost the ratio bounds, so they
/// are not the floor. Twice the worst per-call reading, rounded: 0.03. The figures are in
/// docs/incremental-evaluation.md ("The tick bound gains a per-call floor").
let private tickFloorFactor = 0.03

/// Phase 439 — the factor of the tick condition's second arm (operator ruling 2026-10-12, option C at
/// c = 1.5): a corpus tick passes when `tick <= max(tickBound * full, tickBaselineFactor * baseline)
/// + floor`, `baseline` the same cell's tick on the pre-423 tree (`tickBaselines`). The ratio arm
/// keeps the seam's claim (maintaining no dearer than recomputing) wherever it holds; this arm means
/// a cell cannot fail because the FULL evaluation got faster, only because the TICK got dearer. 1.5
/// and not lower because a recorded figure has no denominator to cancel load: a window the
/// saturation guard (k = 1.25) counts can still inflate the tick by a quarter. Measured on Arm64
/// before the ruling: the arm red at 1.5 on exactly the cells a real 1.4-2.0x append-diff regression
/// had reached (fixed in this phase, `ColumnRead.samePrefix`), green on every other cell.
/// Figures: docs/incremental-evaluation.md, "The tick bound reads its own baseline (Phase 439)".
let private tickBaselineFactor = 1.5

/// Phase 448 — the corpus shapes the incremental seam DECLINES (`Incremental.plan` answers
/// `ReferenceOnly`): a refresh of one is the full evaluation, and its footprint says so with the
/// reason. The refresh-against-full case names each of these and asserts nothing of its time; the
/// main suite pins the list against the plan ("the shapes the seam declines are exactly the named
/// ones"), so a shape cannot come to be declined, or stop being declined, silently. Every other
/// corpus shape is held to a refresh no dearer than the full evaluation it replaces
/// (DECISIONS.md D27). Phase 459: the edit and append tick cases read this list too, and hold a
/// declined shape's tick to its diff and reference evaluation (`judgeDeclinedTick`, D33), so this is
/// the one list all three cases read.
let refreshDeclinedShapes: string list = [ "inner join"; "pivot" ]

/// Phase 448 — the sizes the refresh-against-full case times, for the edit and the append alike.
/// Phase 451 — the append at 20,000 rows included: Phase 448 left it out because an in-place append
/// re-allocated three per-row caches on the large-object heap, and the collections that drew, not the
/// refresh's own work, decided a reading against a full evaluation of a quarter of a millisecond. The
/// caches are chunked now (`RowChunks`, DECISIONS.md D42), and the case draws each call's inputs from
/// a pool (`refreshPool`), so every shape is held at every size (D27's 448.C reach, closed).
let private refreshSizes: int list = [ small; large; 100_000 ]

/// Phase 451 — how many prepared (source, delta) pairs the refresh-against-full case cycles through
/// at `n` rows. Re-refreshing ONE source measured how the collector's heap budget fell, not the code
/// path: Phase 448 read the same cell at 1.05 times the full from a pool of 500 sources and 1.3 to 2.4
/// times from one, the generation-2 count moving from 0 to 17 per 500 calls (D27). A pool gives each
/// call a source of its own, as a consumer's tick has; it is sized so a batched sample at 20,000 rows
/// visits each pair once or twice, and bounded at 100,000 rows, where a source is several megabytes.
let private refreshPool (n: int) : int = if n >= 100_000 then 16 else 128

/// Phase 439 — each corpus cell's one-row tick on the pre-423 tree (`ccbddc7`, the last whose full
/// evaluation paid the `Table` boundary), per CPU architecture (`RuntimeInformation.ProcessArchitecture`),
/// keyed (kind, node, rows) with kind "edit" or "append", in units of the clock leg's calibration
/// baseline: the median, over clean recording legs, of each leg's best counted reading (operator
/// ruling 2026-10-12, the second). Recorded by `gates/record-tick-baselines.ps1`, which prints the
/// block to paste here; refreshing a table is the operator's decision (DECISIONS.md D19). An
/// architecture with no table is NOT passed on this arm by default: the cases print that the table
/// is missing and name the script, and hold such a machine to the ratio arm alone, which is the
/// stricter condition. Phase 461: the X64 table, recorded on the hosted runner the ci clock leg runs
/// on (`.github/workflows/record-tick-baselines.yml`), so CI judges a tick by both arms.
let private tickBaselines: Map<string, Map<string * string * int, float>> =
    Map.ofList
        [
          // Arm64 - recorded 2026-10-12 from ccbddc7, the median of 3 runs' bests, by gates/record-tick-baselines.ps1
          "Arm64",
          Map.ofList
              [ ("append", "byRegion", 1000), 0.005700
                ("append", "byRegion", 20000), 0.134392
                ("append", "byRegion", 100000), 0.475463
                ("append", "filter > groupBy", 1000), 0.005091
                ("append", "filter > groupBy", 20000), 0.139076
                ("append", "filter > groupBy", 100000), 0.601100
                ("append", "filter > groupBy > filter", 1000), 0.005091
                ("append", "filter > groupBy > filter", 20000), 0.128868
                ("append", "filter > groupBy > filter", 100000), 0.638974
                ("append", "filter > sort > limit", 1000), 0.009367
                ("append", "filter > sort > limit", 20000), 0.247557
                ("append", "filter > sort > limit", 100000), 1.249440
                ("append", "group-by high-card", 1000), 0.008349
                ("append", "group-by high-card", 20000), 0.243331
                ("append", "group-by high-card", 100000), 1.924252
                ("append", "inner join", 1000), 0.023620
                ("append", "inner join", 20000), 0.721645
                ("append", "inner join", 100000), 3.873779
                ("append", "lines", 1000), 0.021173
                ("append", "lines", 20000), 0.286092
                ("append", "lines", 100000), 1.709021
                ("append", "pivot", 1000), 0.026064
                ("append", "pivot", 20000), 0.704541
                ("append", "pivot", 100000), 3.883143
                ("append", "sort two keys", 1000), 0.009976
                ("append", "sort two keys", 20000), 0.311953
                ("append", "sort two keys", 100000), 2.135179
                ("append", "window CumulSum", 1000), 0.010383
                ("append", "window CumulSum", 20000), 0.244349
                ("append", "window CumulSum", 100000), 1.814332
                ("edit", "byRegion", 1000), 0.006516
                ("edit", "byRegion", 20000), 0.120749
                ("edit", "byRegion", 100000), 0.673860
                ("edit", "filter > groupBy", 1000), 0.006720
                ("edit", "filter > groupBy", 20000), 0.130116
                ("edit", "filter > groupBy", 100000), 0.900855
                ("edit", "filter > groupBy > filter", 1000), 0.006720
                ("edit", "filter > groupBy > filter", 20000), 0.136428
                ("edit", "filter > groupBy > filter", 100000), 0.852779
                ("edit", "filter > sort > limit", 1000), 0.009978
                ("edit", "filter > sort > limit", 20000), 0.224959
                ("edit", "filter > sort > limit", 100000), 1.408184
                ("edit", "group-by high-card", 1000), 0.009163
                ("edit", "group-by high-card", 20000), 0.193036
                ("edit", "group-by high-card", 100000), 1.639381
                ("edit", "inner join", 1000), 0.025041
                ("edit", "inner join", 20000), 0.676507
                ("edit", "inner join", 100000), 4.056800
                ("edit", "lines", 1000), 0.016901
                ("edit", "lines", 20000), 0.279373
                ("edit", "lines", 100000), 1.620037
                ("edit", "pivot", 1000), 0.026059
                ("edit", "pivot", 20000), 0.532478
                ("edit", "pivot", 100000), 2.969660
                ("edit", "sort two keys", 1000), 0.011810
                ("edit", "sort two keys", 20000), 0.276929
                ("edit", "sort two keys", 100000), 2.072068
                ("edit", "window CumulSum", 1000), 0.011604
                ("edit", "window CumulSum", 20000), 0.244553
                ("edit", "window CumulSum", 100000), 1.137215 ]
          // X64 - recorded 2026-10-24 from ccbddc7 on runner image ubuntu24 20261012.334.1, the median of 3 runs' bests, by gates/record-tick-baselines.ps1
          // Recorded on a hosted runner by .github/workflows/record-tick-baselines.yml (run 40110148786,
          // Phase 461): three legs, none discarded, on an AMD EPYC 7763 with 4 vCPUs. The image is the
          // ubuntu-latest the ci clock leg runs on; an image change can move the table (DECISIONS.md D19).
          "X64",
          Map.ofList
              [ ("append", "byRegion", 1000), 0.006910
                ("append", "byRegion", 20000), 0.126463
                ("append", "byRegion", 100000), 0.868966
                ("append", "filter > groupBy", 1000), 0.005949
                ("append", "filter > groupBy", 20000), 0.104586
                ("append", "filter > groupBy", 100000), 0.722649
                ("append", "filter > groupBy > filter", 1000), 0.006141
                ("append", "filter > groupBy > filter", 20000), 0.105556
                ("append", "filter > groupBy > filter", 100000), 0.730570
                ("append", "filter > sort > limit", 1000), 0.010536
                ("append", "filter > sort > limit", 20000), 0.241954
                ("append", "filter > sort > limit", 100000), 1.405566
                ("append", "group-by high-card", 1000), 0.009981
                ("append", "group-by high-card", 20000), 0.251775
                ("append", "group-by high-card", 100000), 1.593678
                ("append", "inner join", 1000), 0.030843
                ("append", "inner join", 20000), 0.923800
                ("append", "inner join", 100000), 2.992720
                ("append", "lines", 1000), 0.013410
                ("append", "lines", 20000), 0.337548
                ("append", "lines", 100000), 1.822875
                ("append", "pivot", 1000), 0.032630
                ("append", "pivot", 20000), 0.804607
                ("append", "pivot", 100000), 2.721167
                ("append", "sort two keys", 1000), 0.011686
                ("append", "sort two keys", 20000), 0.351948
                ("append", "sort two keys", 100000), 1.683685
                ("append", "window CumulSum", 1000), 0.011303
                ("append", "window CumulSum", 20000), 0.274521
                ("append", "window CumulSum", 100000), 1.276437
                ("edit", "byRegion", 1000), 0.007663
                ("edit", "byRegion", 20000), 0.130651
                ("edit", "byRegion", 100000), 0.811708
                ("edit", "filter > groupBy", 1000), 0.007471
                ("edit", "filter > groupBy", 20000), 0.125912
                ("edit", "filter > groupBy", 100000), 0.861228
                ("edit", "filter > groupBy > filter", 1000), 0.007678
                ("edit", "filter > groupBy > filter", 20000), 0.126296
                ("edit", "filter > groupBy > filter", 100000), 0.859962
                ("edit", "filter > sort > limit", 1000), 0.011706
                ("edit", "filter > sort > limit", 20000), 0.229310
                ("edit", "filter > sort > limit", 100000), 1.456342
                ("edit", "group-by high-card", 1000), 0.010345
                ("edit", "group-by high-card", 20000), 0.194626
                ("edit", "group-by high-card", 100000), 1.309004
                ("edit", "inner join", 1000), 0.031418
                ("edit", "inner join", 20000), 0.786015
                ("edit", "inner join", 100000), 3.076392
                ("edit", "lines", 1000), 0.021689
                ("edit", "lines", 20000), 0.305172
                ("edit", "lines", 100000), 1.651724
                ("edit", "pivot", 1000), 0.032438
                ("edit", "pivot", 20000), 0.767562
                ("edit", "pivot", 100000), 2.573372
                ("edit", "sort two keys", 1000), 0.013218
                ("edit", "sort two keys", 20000), 0.297893
                ("edit", "sort two keys", 100000), 1.590211
                ("edit", "window CumulSum", 1000), 0.013027
                ("edit", "window CumulSum", 20000), 0.260728
                ("edit", "window CumulSum", 100000), 1.579927 ] ]

/// Phase 272 — how much `Delta.diff` may cost beyond minting both tables' keys through the witness,
/// which is the floor of any diff by identity (`KeyString` is the only thing that can say what a key
/// is, and a diff must know every row's key in both tables).
///
/// Measured on this family's Debug build, 20,000 rows, the same machine and the same hour: the
/// row-token diff this phase replaced cost 154.2 ms against a keying floor of 2.89 ms — 53 times its
/// floor, and fourteen times the full evaluation of `pipeline` (10.9 ms) — so this bound is red on
/// the pre-phase tree by a factor of eighteen. The dense diff costs 5.6 ms against 3.0 to 3.3 ms, 1.7
/// to 2.0 times, at both sizes. Three leaves half as much again for a loaded machine; it is not a
/// number to raise when the evaluator moves, because the evaluator is not in it.
///
/// **Phase 282 moved the bound from the clock to the allocator, and tightened it from three to two.**
/// The claim is about work — the keying plus a constant, not a token string per cell — so it is held
/// on the bytes the diff allocates against the bytes the keying allocates, on the calling thread,
/// where no other process can reach it. Measured: 1.50 times at 20,000 rows and 1.52 at 1,000, the
/// same on every run, where the clock read 1.8 to 2.1 and 4.1 under an injected token-per-cell
/// regression that allocates 3.23 times the floor (red here). The pre-272 row-token diff minted
/// strings per CELL, several times the keying's one per row. The diff's key count is asserted
/// beside it, exactly: one per row per table, so Phase 273's regression (a second minting, which
/// the clock scored at 2.14 against its bound of 3, green) is red too.
let private diffFloorAllocBound = 2.0

/// A table of `n` rows over four columns — a string identity, a grouping key of bounded cardinality,
/// and two integer measures. The identity is what `RowIdentity.byColumn` keys on; the grouping key
/// is bounded so the `GroupBy` produces a small result whatever the source size, which keeps the
/// measurement about the SOURCE scan rather than about the output.
let private build (n: int) : Table =
    { Schema =
        [ Field.create "id" StringType
          Field.create "grp" StringType
          Field.create "a" IntType
          Field.create "b" IntType ]
      Columns =
        [ KitColumn.create "id" StringType [ for i in 0 .. n - 1 -> Str("r" + string i) ]
          KitColumn.create "grp" StringType [ for i in 0 .. n - 1 -> Str("g" + string (i % 17)) ]
          KitColumn.create "a" IntType [ for i in 0 .. n - 1 -> Int i ]
          KitColumn.create "b" IntType [ for i in 0 .. n - 1 -> Int(i % 7) ] ]

    }

/// Phase 321 — `build`'s table with DECIMAL identity, grouping key and summed measure: the id is a
/// decimal (`RowIdentity.byColumn` keys it through the canonical token, one key per row), the
/// grouping key a decimal of bounded cardinality, and `b` a decimal, so `pipeline`'s `Sum` is an
/// exact decimal sum. `a` stays the int `editOne` edits and the filter reads.
let private buildDecimal (n: int) : Table =
    let dec (text: string) =
        match Cell.decimal text with
        | Some c -> c
        | None -> failwithf "not decimal text: %s" text

    { Schema =
        [ Field.create "id" DecimalType
          Field.create "grp" DecimalType
          Field.create "a" IntType
          Field.create "b" DecimalType ]
      Columns =
        [ KitColumn.create "id" DecimalType [ for i in 0 .. n - 1 -> dec (string i + ".5") ]
          KitColumn.create "grp" DecimalType [ for i in 0 .. n - 1 -> dec (string (i % 17) + ".25") ]
          KitColumn.create "a" IntType [ for i in 0 .. n - 1 -> Int i ]
          KitColumn.create "b" DecimalType [ for i in 0 .. n - 1 -> dec (string (i % 7) + ".01") ] ] }

/// Edit ONE row of the table — the delta the incremental seam is meant to answer cheaply.
let private editOne (t: Table) : Table =
    let n = Table.rowCount t

    { t with
        Columns =
            t.Columns
            |> List.map (fun c ->
                if c.Name <> "a" then
                    c
                else
                    KitColumn.create
                        c.Name
                        c.Type
                        (Column.toCells c |> List.mapi (fun i cell -> if i = n / 2 then Int -1 else cell))) }

/// The probe's pipeline: a row-local predicate every row satisfies (so the evaluator really does
/// evaluate one expression per row — a filter that discarded rows would flatter the larger size),
/// then a grouping with two aggregates.
let private pipeline: Transform list =
    [ Filter(Binary(Ge, Col "a", Lit(Int -10)))
      GroupBy(
          [ "grp" ],
          [ { Name = "n"
              Fn = Count
              Of = "a"
              Weight = None }
            { Name = "s"
              Fn = Sum
              Of = "b"
              Weight = None } ]
      ) ]

/// The same pipeline with a row expression that costs something to evaluate — sixteen nesting
/// levels, 129 expression nodes, rather than one comparison.
///
/// It was the instrument for a DIFFERENT claim from the one-comparison case, and Phase 206's finding
/// was that the two answers differed: the seam's whole proposition is "evaluate the row expression
/// once instead of n times", so what it saves is n−1 evaluations of THAT expression, while what it
/// spent was its own per-source-row bookkeeping — an identity token, its uniqueness check, two
/// lookups into the prior row-cell map, a group-membership entry, all string-keyed
/// persistent-map operations that did not shrink when the expression did.
///
/// **Phase 208 removed that spend, so both cases now assert.** What this pipeline still measures that
/// the trivial one does not is the MARGIN: the full evaluation's cost rises with the expression while
/// the refresh's barely moves, so this is where the seam's saving is largest and where a regression in
/// the expression-avoidance half (rather than in the bookkeeping half) would show first. See the
/// "what it costs on the clock" section of docs/incremental-evaluation.md.
let private costlyPipeline: Transform list =
    // Addition and subtraction only, alternating, so the running value stays inside int32 whatever
    // the depth. Core refuses a silent wrap (Phase 39), so a multiplying chain overflows and the
    // test would be measuring an error path rather than an expression.
    let rec nest n e =
        if n = 0 then
            e
        else
            nest
                (n - 1)
                (Binary(Sub, Binary(Add, e, Binary(Add, Col "b", Lit(Int 2))), Binary(Add, Col "b", Lit(Int 1))))

    [ Filter(Binary(Ge, nest 16 (Col "a"), Lit(Int -1)))
      GroupBy(
          [ "grp" ],
          [ { Name = "n"
              Fn = Count
              Of = "a"
              Weight = None }
            { Name = "s"
              Fn = Sum
              Of = "b"
              Weight = None } ]
      ) ]

/// Phase 207 — a top-10 board: a row-local predicate every row satisfies, a sort, and the cut.
/// This is the shape the `Limit` admission was asked for, and it differs from `pipeline` above in
/// what the FULL evaluation costs as well as in what the refresh does: a full evaluation sorts the
/// whole frame every tick, while a restricted refresh merges the named rows into the order it
/// already holds. So the top-N case is the one where the seam has a second saving to show — and
/// whether that is enough to beat the baseline with a ONE-COMPARISON predicate is a question this
/// phase measured rather than assumed, because Phase 206 measured the same question for
/// `Filter > GroupBy` and the answer was no.
let private topNPipeline: Transform list =
    [ Filter(Binary(Ge, Col "a", Lit(Int -10)))
      Transform.sortBy [ "a", Desc ]
      Transform.limit 10 0 ]

/// The same top-N board with the 129-node row expression, for the same reason `costlyPipeline`
/// exists: it is the instrument for the claim that is actually the seam's, which is about the size
/// of the ROW EXPRESSION rather than the size of the table.
let private costlyTopNPipeline: Transform list =
    let rec nest n e =
        if n = 0 then
            e
        else
            nest
                (n - 1)
                (Binary(Sub, Binary(Add, e, Binary(Add, Col "b", Lit(Int 2))), Binary(Add, Col "b", Lit(Int 1))))

    [ Filter(Binary(Ge, nest 16 (Col "a"), Lit(Int -1)))
      Transform.sortBy [ "a", Desc ]
      Transform.limit 10 0 ]

/// Phase 202 — a `Having`: the same grouping as `pipeline`, with a filter over the GROUP table
/// after it. This is the shape the seam declined until this phase, and it is the one whose tail
/// work is bounded by the group count rather than by the row count — `build` holds the grouping key
/// to seventeen values whatever the source size, so the tail evaluates seventeen predicates where
/// the prefix evaluates `n`.
let private groupTailPipeline: Transform list =
    [ Filter(Binary(Ge, Col "a", Lit(Int -10)))
      GroupBy(
          [ "grp" ],
          [ { Name = "n"
              Fn = Count
              Of = "a"
              Weight = None }
            { Name = "s"
              Fn = Sum
              Of = "b"
              Weight = None } ]
      )
      Filter(Binary(Gt, Col "n", Lit(Int 0))) ]

/// The same `Having` with the 129-node row expression, for the reason `costlyPipeline` exists: the
/// seam's proposition is about the size of the ROW EXPRESSION, not the size of the table, and the
/// two shapes give different answers.
let private costlyGroupTailPipeline: Transform list =
    let rec nest n e =
        if n = 0 then
            e
        else
            nest
                (n - 1)
                (Binary(Sub, Binary(Add, e, Binary(Add, Col "b", Lit(Int 2))), Binary(Add, Col "b", Lit(Int 1))))

    [ Filter(Binary(Ge, nest 16 (Col "a"), Lit(Int -1)))
      GroupBy(
          [ "grp" ],
          [ { Name = "n"
              Fn = Count
              Of = "a"
              Weight = None }
            { Name = "s"
              Fn = Sum
              Of = "b"
              Weight = None } ]
      )
      Filter(Binary(Gt, Col "n", Lit(Int 0))) ]

/// The two ways to decide which rows a `Limit` keeps, as functions of the frame alone — the
/// shipped shape and the one it was deliberately not written as, each COUNTING the element visits
/// it makes.
///
/// These are MODELS of the step rather than a second evaluator, and they are here because the
/// claim they prove is otherwise unfalsifiable: "the maintenance adds no third quadratic class" is
/// a statement about a cost curve, and a cost curve is only a finding if the shape it excludes can
/// be shown to fail the same instrument. The naive form is the obvious one — decide each row's
/// membership by asking where it sits in the ordered frame — and a list index lookup walks from the
/// head every time, which is exactly the access pattern Phase 206 spent itself removing from three
/// files.
///
/// **They are COUNTED and not timed, and that is a finding of this phase rather than a preference.**
/// A timed version was written first and measured 12 against 62 on the 1,000 → 20,000 span where a
/// pure quadratic scores 400 — the naive shape passing the very bound it exists to fail. The cause
/// is that both functions are small and tight, so the SMALL size is measured in tier-0 JIT code and
/// the large one in tier-1 after the loop has been promoted, which deflates the ratio by roughly the
/// factor observed; carrying it as a string-keyed frame added a second confound, since string
/// equality rejects on length and the two sizes do not draw their lengths from the same
/// distribution. Neither confound touches the family's other cases, which time work heavy enough to
/// reach tier-1 during their own warm-up. Counting removes both: the numbers below are exact,
/// identical on every host, and carry no clock — which is what the rest of this seam's instruments
/// already do (GP6), and the reason the footprint was built that way in the first place.
let private keepPositional (steps: int ref) (lo: int) (keep: int) (frame: int list) : int list =
    let rec go acc i =
        function
        | [] -> List.rev acc
        | t :: tail ->
            steps.Value <- steps.Value + 1

            if i >= lo && i - lo < keep then
                go (t :: acc) (i + 1) tail
            else
                go acc (i + 1) tail

    go [] 0 frame

let private keepByIndexLookup (steps: int ref) (lo: int) (keep: int) (frame: int list) : int list =
    let indexOf t =
        let rec find i =
            function
            | [] -> -1
            | x :: tail ->
                steps.Value <- steps.Value + 1
                if x = t then i else find (i + 1) tail

        find 0 frame

    frame
    |> List.filter (fun t ->
        steps.Value <- steps.Value + 1
        let i = indexOf t
        i >= lo && i - lo < keep)

/// The BEST of `runs` timings, after one discarded warm-up and with the heap settled first.
///
/// The minimum, not the median or the mean, and that is the one methodological choice in this file
/// worth defending. Measurement noise here is strictly ADDITIVE — a collection, a scheduler steal,
/// another core waking — so no sample can come in under the true cost and the smallest sample is
/// the best estimate of it. A median still carries whatever contention was present for half the
/// run, which at these sizes is most of the variance: the first cut of this family used one and the
/// same measurement scored 38 standalone and 65 at the end of the full suite, against a bound of 60.
/// A ratio of two noisy numbers is twice as noisy again, so the estimator is what decides whether
/// this family is a gate or a coin toss.
///
/// The collection before each sample is for the same reason in the other direction: a collection
/// triggered by the PREVIOUS sample's garbage must not be billed to this one.
///
/// Phase 282 made it public so every clock figure in the suite uses the same estimator: `PlanTests`
/// timed with a MEAN of five, which carried exactly the noise this function was written to remove.
let bestMs (runs: int) (f: unit -> unit) : float =
    f ()

    [ for _ in 1..runs ->
          System.GC.Collect()
          System.GC.WaitForPendingFinalizers()
          let sw = Stopwatch.StartNew()
          f ()
          sw.Stop()
          sw.Elapsed.TotalMilliseconds ]
    |> List.min

/// Phase 282 — the bytes one call of `f` allocates on the calling thread: a COUNT of work, exact and
/// indifferent to what else the machine is doing.
///
/// Three calls first, so the JIT has settled the code: a method still running in its first tier can
/// allocate what the optimised tier keeps on the stack, and the figure should not depend on which
/// tier happened to run. Then the minimum of three samples, for the same reason `bestMs` takes one —
/// anything else on the thread can only ADD bytes. `GC.GetAllocatedBytesForCurrentThread` counts the
/// calling thread alone, so neither another test nor another process can move it; Phase 273 used the
/// same counter to settle a dispute its clock could not.
let allocatedBytes (f: unit -> unit) : int64 =
    f ()
    f ()
    f ()

    [ for _ in 1..3 ->
          let before = System.GC.GetAllocatedBytesForCurrentThread()
          f ()
          System.GC.GetAllocatedBytesForCurrentThread() - before ]
    |> List.min

/// Measure `f` at both sizes and report `(smallMs, largeMs, ratio)`, printing the row so a gate log
/// carries the numbers a reader would otherwise have to re-measure.
let private scaling (label: string) (f: Table -> unit) : float * float * float =
    let ts = build small
    let tl = build large
    let a = bestMs 5 (fun () -> f ts)
    let b = bestMs 5 (fun () -> f tl)
    let r = if a <= 0.0 then infinity else b / a
    printfn "  [scaling] %-28s %7.2f ms @ %d -> %8.2f ms @ %d   ratio %6.2f" label a small b large r
    a, b, r

/// `scaling` over caller-built inputs at two caller-chosen sizes (Phase 264), returning the ratio. The
/// join and pivot cases build their own tables, and the shape they refuse was quadratic at sizes a
/// test could not afford to reach with `build`'s twenty thousand rows: the pre-phase join at that
/// size is four hundred million key comparisons.
let private scalingAt (label: string) (lo: int) (hi: int) (mk: int -> (unit -> unit)) : float =
    let fLo = mk lo
    let fHi = mk hi
    // The LARGE size first: its runs promote the evaluator's code to the JIT's optimised tier before
    // the small leg is timed. Timed small-first, the small leg ran partly unoptimised and its inflated
    // figure deflated the ratio — the pre-phase join scored 126 that way rather than a quadratic's
    // four hundred, too close to the bound to discriminate.
    let b = bestMs 5 fHi
    let a = bestMs 5 fLo
    let r = if a <= 0.0 then infinity else b / a
    printfn "  [scaling] %-28s %7.2f ms @ %d -> %8.2f ms @ %d   ratio %6.2f" label a lo b hi r
    r

/// The join and pivot cases' two sizes: the same twenty-fold step as `small` to `large`, so the same
/// `ratioBound` applies, at a quarter of the rows.
let private joinSmall = 250
let private joinLarge = 5_000

// ---------------------------------------------------------------------------
//  Phase 283 — the Phase 262 corpus, for the tick family.
//
//  The ten nodes of `benchmarks/Fuaran.Core.Compute.Benchmarks/Corpus.fs` as the
//  Phase 272 / 274 probe measured them: an input, the pipeline, the identity
//  column and a one-row edit. Copied rather than referenced, because the test
//  project does not (and should not) depend on the benchmark project; the doc's
//  tables (docs/incremental-evaluation.md) are over exactly these shapes.
// ---------------------------------------------------------------------------

/// One corpus node: the source at `n` rows, its identity column, the parameter environment, the
/// pipeline, and the one-row edit a tick answers.
type private CorpusNode =
    { Name: string
      IdCol: string
      Env: Map<string, Cell>
      Mk: int -> Table
      EditCol: string
      EditTo: Cell
      Pipe: int -> Transform list }

let private corpusRegions = [| "north"; "south"; "east"; "west"; "central" |]

let private corpusOrders n : Table =
    { Schema =
        [ Field.create "id" IntType
          Field.create "region" StringType
          Field.create "qty" IntType
          Field.create "price" FloatType ]
      Columns =
        [ KitColumn.create "id" IntType [ for i in 0 .. n - 1 -> Int i ]
          KitColumn.create "region" StringType [ for i in 0 .. n - 1 -> Str corpusRegions[(i * 3 + i / 7) % 5] ]
          KitColumn.create "qty" IntType [ for i in 0 .. n - 1 -> Int(1 + (i * 7 + i / 3) % 20) ]
          KitColumn.create "price" FloatType [ for i in 0 .. n - 1 -> Float(float (4 + (i * 13) % 397) * 0.25) ] ] }

let private corpusAmount = Derive("amount", Binary(Mul, Col "qty", Col "price"))

let private corpusTwoAggs =
    GroupBy(
        [ "grp" ],
        [ { Name = "n"
            Fn = Count
            Of = "a"
            Weight = None }
          { Name = "s"
            Fn = Sum
            Of = "b"
            Weight = None } ]
    )

let private corpusEveryRow = Filter(Binary(Ge, Col "a", Lit(Int -10)))

let private corpusSheetEnv = Map.ofList [ "threshold", Float 500.0 ]

let private corpusNodes: CorpusNode list =
    let joinLeft n : Table =
        { Schema = [ Field.create "k" IntType; Field.create "a" IntType ]
          Columns =
            [ KitColumn.create "k" IntType [ for i in 0 .. n - 1 -> Int((i * 7919) % n) ]
              KitColumn.create "a" IntType [ for i in 0 .. n - 1 -> Int i ] ] }

    let joinRight n : Table =
        { Schema = [ Field.create "rk" IntType; Field.create "b" IntType ]
          Columns =
            [ KitColumn.create "rk" IntType [ for i in 0 .. n - 1 -> Int((i * 104729) % n) ]
              KitColumn.create "b" IntType [ for i in 0 .. n - 1 -> Int i ] ] }

    let groupTable n : Table =
        let keys = max 1 (n / 2)

        { Schema =
            [ Field.create "rid" IntType
              Field.create "key" StringType
              Field.create "v" IntType ]
          Columns =
            [ KitColumn.create "rid" IntType [ for i in 0 .. n - 1 -> Int i ]
              KitColumn.create "key" StringType [ for i in 0 .. n - 1 -> Str("k" + string (i % keys)) ]
              KitColumn.create "v" IntType [ for i in 0 .. n - 1 -> Int(i % 100) ] ] }

    let pivotTable n : Table =
        { Schema =
            [ Field.create "rid" IntType
              Field.create "idx" StringType
              Field.create "on" StringType
              Field.create "v" FloatType ]
          Columns =
            [ KitColumn.create "rid" IntType [ for i in 0 .. n - 1 -> Int i ]
              KitColumn.create "idx" StringType [ for i in 0 .. n - 1 -> Str("i" + string (i % 100)) ]
              KitColumn.create "on" StringType [ for i in 0 .. n - 1 -> Str("o" + string ((i / 100) % 50)) ]
              KitColumn.create "v" FloatType [ for i in 0 .. n - 1 -> Float(float (i % 13) * 0.5) ] ] }

    let windowTable n : Table =
        { Schema = [ Field.create "seq" IntType; Field.create "v" IntType ]
          Columns =
            [ KitColumn.create "seq" IntType [ for i in 0 .. n - 1 -> Int i ]
              KitColumn.create "v" IntType [ for i in 0 .. n - 1 -> Int(i % 10) ] ] }

    let sortTable n : Table =
        { Schema = [ Field.create "k1" StringType; Field.create "k2" IntType ]
          Columns =
            [ KitColumn.create "k1" StringType [ for i in 0 .. n - 1 -> Str("c" + string (i % 100)) ]
              KitColumn.create "k2" IntType [ for i in 0 .. n - 1 -> Int((i * 7919) % n) ] ] }

    [ { Name = "lines"
        IdCol = "id"
        Env = corpusSheetEnv
        Mk = corpusOrders
        EditCol = "qty"
        EditTo = Int 99
        Pipe = fun _ -> [ corpusAmount; Derive("big", Binary(Ge, Col "amount", Param "threshold")) ] }
      { Name = "byRegion"
        IdCol = "id"
        Env = corpusSheetEnv
        Mk = corpusOrders
        EditCol = "qty"
        EditTo = Int 99
        Pipe =
          fun _ ->
              [ corpusAmount
                GroupBy(
                    [ "region" ],
                    [ { Name = "total"
                        Fn = Sum
                        Of = "amount"
                        Weight = None }
                      { Name = "n"
                        Fn = Count
                        Of = "amount"
                        Weight = None } ]
                ) ] }
      { Name = "filter > groupBy"
        IdCol = "id"
        Env = Map.empty
        Mk = build
        EditCol = "a"
        EditTo = Int -1
        Pipe = fun _ -> [ corpusEveryRow; corpusTwoAggs ] }
      { Name = "filter > sort > limit"
        IdCol = "id"
        Env = Map.empty
        Mk = build
        EditCol = "a"
        EditTo = Int -1
        Pipe = fun _ -> [ corpusEveryRow; Transform.sortBy [ "a", Desc ]; Transform.limit 10 0 ] }
      { Name = "filter > groupBy > filter"
        IdCol = "id"
        Env = Map.empty
        Mk = build
        EditCol = "a"
        EditTo = Int -1
        Pipe = fun _ -> [ corpusEveryRow; corpusTwoAggs; Filter(Binary(Gt, Col "n", Lit(Int 0))) ] }
      { Name = "inner join"
        IdCol = "k"
        Env = Map.empty
        Mk = joinLeft
        EditCol = "a"
        EditTo = Int -1
        Pipe = fun n -> [ Join(Embedded(joinRight n), [ "k", "rk" ], Inner) ] }
      { Name = "group-by high-card"
        IdCol = "rid"
        Env = Map.empty
        Mk = groupTable
        EditCol = "v"
        EditTo = Int 777
        Pipe =
          fun _ ->
              [ GroupBy(
                    [ "key" ],
                    [ { Name = "s"
                        Fn = Sum
                        Of = "v"
                        Weight = None }
                      { Name = "n"
                        Fn = Count
                        Of = "v"
                        Weight = None } ]
                ) ] }
      { Name = "pivot"
        IdCol = "rid"
        Env = Map.empty
        Mk = pivotTable
        EditCol = "v"
        EditTo = Float 99.5
        Pipe =
          fun _ ->
              [ Pivot
                    { Index = [ "idx" ]
                      On = "on"
                      Values = "v"
                      Agg = Sum } ] }
      { Name = "window CumulSum"
        IdCol = "seq"
        Env = Map.empty
        Mk = windowTable
        EditCol = "v"
        EditTo = Int 55
        Pipe =
          fun _ ->
              [ Window
                    { PartitionBy = []
                      OrderBy = [ "seq", Asc ]
                      Fn = CumulSum
                      Of = "v"
                      As = "cs" } ] }
      { Name = "sort two keys"
        IdCol = "k2"
        Env = Map.empty
        Mk = sortTable
        EditCol = "k1"
        EditTo = Str "c7"
        Pipe = fun _ -> [ Transform.sortBy [ "k1", Asc; "k2", Desc ] ] } ]

/// Set one cell — the corpus's one-row edit, as the probe made it.
let private setCell (colName: string) (row: int) (v: Cell) (t: Table) : Table =
    { t with
        Columns =
            t.Columns
            |> List.map (fun c ->
                if c.Name <> colName then
                    c
                else
                    KitColumn.create
                        c.Name
                        c.Type
                        (Column.toCells c |> List.mapi (fun i x -> if i = row then v else x))) }

/// Phase 451 — `appendTo` with the node's table of `n + k` rows (`big`) built by the caller, so a
/// pool of appends to one table builds it once.
let private appendFrom (big: Table) (nd: CorpusNode) (k: int) (t: Table) : Table =
    let n = Table.rowCount t

    { t with
        Columns =
            t.Columns
            |> List.map (fun c ->
                let extra =
                    if c.Name = nd.IdCol then
                        [ for j in 0 .. k - 1 ->
                              match List.head (Column.toCells c) with
                              | Int _ -> Int(10_000_000 + n + j)
                              | _ -> Str("z" + string (n + j)) ]
                    else
                        Column.toCells (Table.tryColumn c.Name big).Value |> List.skip n

                KitColumn.create c.Name c.Type (Column.toCells c @ extra)) }

/// Phase 359 — `t` with `k` rows APPENDED the way `ColumnOps.AppendRows` appends them: every column's list is
/// `before @ extra`, so the prefix's cells are the very cells of `t`, in new lists. The appended rows
/// are row `n` onwards of `nd.Mk (n + k)`, except in the identity column, which takes keys no row of
/// `t` holds (the corpus's integer ids are below `n`, its string ids `r<i>`).
let private appendTo (nd: CorpusNode) (k: int) (t: Table) : Table =
    appendFrom (nd.Mk(Table.rowCount t + k)) nd k t

/// Phase 459 — the rounds and the shortest sample of `pairedReading` (an odd count of rounds, so the
/// median is one round's ratio).
let private pairedRounds = 25

let private pairedSpanMs = 2.0

/// Phase 605 — what `pairedReading` reports for two closures `f` and `g`.
type private PairReading =
    {
        /// The pair estimator: the MEDIAN, over the rounds, of `f`'s sample over `g`'s sample in the
        /// same round. Every ratio claim in the clock leg is judged by it.
        Ratio: float
        /// The best (minimum) per-call figure of each side, the `bestMs` reading, printed beside it.
        FBestMs: float
        GBestMs: float
    }

/// Phase 459, Phase 605 — two closures timed against each other in BATCHED samples (each sample
/// repeats a closure until it spans at least `pairedSpanMs`, so a 1,000-row node whose one call takes
/// a hundredth of a millisecond is timed over a window the clock can resolve): one call count for
/// both (calibrated on the first), the samples INTERLEAVED, the order alternating from one round to
/// the next (fg, gf, fg, ...), a full collection before every sample.
///
/// Phase 459 took the best of `pairedRounds` of each side. Phase 605 judges a ratio by the median of
/// the per-round ratios instead: the two samples of one round are what share one machine state, while
/// the best of each side is two minima that may come from different rounds, so a load that lifts every
/// `f` sample but spares one `g` sample still moves it. The median discards the rounds a preemption
/// split. The collection before every sample is load-bearing, measured: with one collection per
/// four samples (f g g f, then g f f g) a declined 20,000-row pivot read x1.4 to x1.8 of the same work,
/// each sample paying for its neighbour's garbage, and x1.00 to x1.02 with one per sample.
let private pairedReading (f: unit -> unit) (g: unit -> unit) : PairReading =
    f ()
    g ()
    f ()
    g ()

    let sample (h: unit -> unit) (calls: int) =
        let sw = Stopwatch.StartNew()

        for _ in 1..calls do
            h ()

        sw.Stop()
        sw.Elapsed.TotalMilliseconds

    let rec calibrate (calls: int) =
        if calls >= 100_000 || sample f calls >= pairedSpanMs then
            calls
        else
            calibrate (calls * 2)

    let calls = calibrate 1
    let fs = ResizeArray<float>()
    let gs = ResizeArray<float>()

    for round in 1..pairedRounds do
        let first, second, firstOut, secondOut =
            if round % 2 = 1 then f, g, fs, gs else g, f, gs, fs

        System.GC.Collect()
        System.GC.WaitForPendingFinalizers()
        firstOut.Add(sample first calls / float calls)
        System.GC.Collect()
        System.GC.WaitForPendingFinalizers()
        secondOut.Add(sample second calls / float calls)

    let ratios = Seq.map2 (/) fs gs |> Seq.sort |> Array.ofSeq

    { Ratio = ratios[ratios.Length / 2]
      FBestMs = Seq.min fs
      GBestMs = Seq.min gs }

/// Phase 605 — the GC collections `pairedReading` forces itself (one before every sample), so a caller
/// counting the generation-2 collections a measurement drew can subtract them.
let private pairedForcedCollections = 2 * pairedRounds

// ---------------------------------------------------------------------------
//  Phase 282 — the clock leg.
//
//  Every case below `clockTests` asserts TIME, and none of them runs in the
//  main suite. `clockTests` carries no `[<Tests>]` attribute, so the default
//  run cannot discover it (exclusion by construction, not by a filter that
//  could match nothing); the test entry point runs it alone, in its own
//  process, when asked: `dotnet run --project tests/Fuaran.Core.Compute.Tests
//  -- --clock-leg`. `verify.ps1` runs that after the main suite.
//
//  Three things make the leg measure the code rather than the machine:
//    - nothing else runs in the process (the main suite's parallel lists used
//      to run beside `testSequenced`, which orders its own cases only);
//    - the process asks for above-normal scheduling priority, so ordinary
//      work elsewhere on the machine yields to it for the seconds it runs;
//    - a case fails only if the SAME cell fails on each of THREE attempts (for a
//      case that judges many cells, Phase 449). A regression fails every time in
//      the cell it reached; a loaded window rarely fails three times running.
//      Every attempt is printed.
//  The leg counts the cases whose bodies actually ran and the entry point
//  fails it on fewer than `clockInventory`: a filter that matches nothing
//  passes vacuously, and one with the wrong separator has done that here.
// ---------------------------------------------------------------------------

/// How many cases the clock leg holds: the CLOCK rows of the inventory in docs/incremental-evaluation.md
/// ("The gate measures work, not the machine"). A literal, deliberately, and pinned against the list
/// by a main-suite case: the leg's run count is checked against THIS number, so a case dropped from
/// the list without the inventory moving is red in both places.
let clockInventory = 17

let mutable private clockRuns = 0

/// The number of clock cases whose bodies have run in this process.
let clockCasesRun () = clockRuns

/// How many COUNTED attempts a clock case gets. A timing assertion is red only if it is red on every
/// one. Since Phase 285 an attempt counts only when its window was not saturated (`Calibration`).
let private clockAttempts = 3

/// Phase 285 — the calibration workload that tells the clock leg when the machine is busy.
///
/// Three attempts inside one loaded window are three samples of the same window: they cannot tell
/// "slower code" from "busier machine". So the leg times a FIXED workload that touches no code under
/// test, immediately before and after every clock case's measurement (and, in the two long tick
/// cases, between cells), and compares those readings with the leg's own quiet baseline.
///
/// The workload is an integer multiply-xor chain: every step depends on the one before, so it runs
/// at exactly the rate the core it is scheduled on retires dependent integer work, and it allocates
/// and touches no memory at all — it cannot move the collector the cases are timed against. One run
/// is a fixed 2^22 steps (about 6 ms on the reference machine); a READING is the best of nine runs,
/// the same minimum-of-runs estimator `bestMs` uses, so a reading moves with
/// sustained load and not with one preemption.
///
/// A memory walk was measured and REJECTED (doc, "The clock leg knows when the machine is busy"):
/// a pointer chase over a 4 MB ring read 0.67x to 1.8x its own baseline on a quiet machine, and ran
/// FASTER under an all-core burner than quiet (the burner holds the clock frequency up), so it
/// could neither stay below k when quiet nor rise above it under load. The integer chain read
/// within 1.05x of its baseline quiet and 1.17x above it under the burner.
module Calibration =
    let private steps = 1 <<< 22
    let private runsPerReading = 9

    let mutable private sink = 0L

    let private runOnce () : float =
        let t0 = Stopwatch.GetTimestamp()
        let mutable acc = 0x5851F42DL

        for s in 1..steps do
            acc <- (acc ^^^ int64 s) * 0x100000001B3L

        let t1 = Stopwatch.GetTimestamp()
        // Published, so the loop cannot be removed as dead code.
        sink <- sink ^^^ acc
        float (t1 - t0) * 1000.0 / float Stopwatch.Frequency

    /// One calibration reading, in ms: the best of `runsPerReading` runs of the fixed workload.
    let reading () : float =
        let mutable best = runOnce ()

        for _ in 2..runsPerReading do
            best <- min best (runOnce ())

        best

    /// How many readings the leg-start baseline takes the best of.
    let baselineRuns = 15

    /// The saturation factor k: a window is saturated when any of its readings exceeds k times the
    /// baseline, or its highest reading exceeds k times its lowest. Measured, not chosen — the quiet
    /// and loaded distributions it sits between are in docs/incremental-evaluation.md ("The clock
    /// leg knows when the machine is busy").
    let k = 1.25

    /// A case gives up after this many saturated windows; the leg's verdict is then "machine
    /// saturated, no verdict" for it (exit 3), never red and never green.
    let maxDiscarded = 5

    /// The leg-wide budget for discarded windows and their back-off, in seconds. Once the leg has
    /// spent this long on windows it threw away, a further saturated window ends its case at once:
    /// the gate queue's run time stays bounded on a machine that never quietens.
    let legBudgetSeconds = 600.0

    /// The back-off before retrying a saturated window: 2 s, doubling, at most 16 s.
    let backoffMs (discarded: int) : int =
        min 16_000 (2_000 * (1 <<< (discarded - 1)))

    let mutable private baseline = nan

    /// The leg's quiet baseline: measured on first use (the leg's entry point forces it before any
    /// case runs), the best of `baselineRuns` readings after a warm-up, and then FIXED for the leg.
    /// It is not lowered by a later, faster reading: on a laptop-class CPU the integer chain alone
    /// reads across a 1.6x range as the clock frequency moves with the leg's own work, and a baseline
    /// ratcheted down to the fastest reading ever seen judged every ordinary window saturated (the
    /// measurement is in the doc). The guard that matters to a ratio verdict is the bracket
    /// disagreement below, which a frequency change and a load change both trip.
    let baselineMs () : float =
        if System.Double.IsNaN baseline then
            reading () |> ignore
            baseline <- List.min [ for _ in 1..baselineRuns -> reading () ]

        baseline

    let mutable private window: float list option = None

    /// A reading taken inside the current window and added to it; outside a window it does nothing.
    let checkpoint () =
        match window with
        | Some rs -> window <- Some(reading () :: rs)
        | None -> ()

    /// Open a window: the bracket's first reading.
    let openWindow () =
        baselineMs () |> ignore
        window <- Some [ reading () ]

    /// Close the window: its readings, in order, and the baseline they are judged against.
    let closeWindow () : float list * float =
        let c = reading ()
        let rs = List.rev (c :: defaultArg window [])
        window <- None
        rs, baseline

    /// Saturated: a reading above k times the baseline, or two CONSECUTIVE readings disagreeing by
    /// more than k. Consecutive, not highest-against-lowest: in a window with checkpoints between
    /// cells each cell's measurement sits between two consecutive readings, and it is the load
    /// change across THAT bracket that can move the cell's ratio. A long window's slow drift from
    /// one cell to the next does not touch any one cell's tick-against-full comparison.
    let saturated (baselineMs: float) (readings: float list) : bool =
        List.exists (fun r -> r > k * baselineMs) readings
        || readings |> List.pairwise |> List.exists (fun (a, b) -> max a b > k * min a b)

/// What a clock case ended as (Phase 285): a verdict from an unsaturated window, or none.
type ClockVerdict =
    | ClockGreen
    | ClockRed
    | ClockSaturated
    | ClockErrored

/// One clock case's account: attempts counted, windows discarded as saturated, and its verdict.
type ClockOutcome =
    { Name: string
      Counted: int
      Discarded: int
      Verdict: ClockVerdict }

let private clockOutcomeLog = System.Collections.Generic.List<ClockOutcome>()

/// Every clock case's outcome, in the order the cases ran.
let clockOutcomes () : ClockOutcome list = List.ofSeq clockOutcomeLog

/// The calibration baseline as it stands (the leg's entry point forces and prints it at leg start).
let clockBaselineMs () : float = Calibration.baselineMs ()

/// The tick condition's per-call floor, in ms on this machine: `tickFloorFactor` calibration
/// baselines (operator ruling 2026-10-02; see `tickBound`).
let private tickFloorMs () : float =
    tickFloorFactor * Calibration.baselineMs ()

/// The architecture `tickBaselines` is read under on this machine.
let private tickBaselineArchitecture: string =
    string System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture

/// Phase 439 — the second arm's allowance for one corpus cell, in ms on this machine:
/// `tickBaselineFactor` times the cell's recorded pre-423 tick (`tickBaselines`), or, where this
/// architecture or this cell has no recorded figure, the message saying so — which the cases print
/// and carry into their failure, so a missing table is never a silent pass and never a silent
/// loosening.
let private tickBaselineAllowanceMs (kind: string) (node: string) (rows: int) : Result<float, string> =
    match Map.tryFind tickBaselineArchitecture tickBaselines with
    | None ->
        Error(
            sprintf
                "NO TICK BASELINE TABLE for architecture %s: only the %.1f x full arm is asserted here; record one with gates/record-tick-baselines.ps1 and paste it into ScalingTests.tickBaselines (DECISIONS.md D19)"
                tickBaselineArchitecture
                tickBound
        )
    | Some table ->
        match Map.tryFind (kind, node, rows) table with
        | Some units -> Ok(tickBaselineFactor * units * Calibration.baselineMs ())
        | None ->
            Error(
                sprintf
                    "NO TICK BASELINE for %s %s @ %d in the %s table: only the %.1f x full arm is asserted for it; re-record with gates/record-tick-baselines.ps1 (DECISIONS.md D19)"
                    kind
                    node
                    rows
                    tickBaselineArchitecture
                    tickBound
            )

/// Phase 439 — the two corpus tick cases' condition for one cell, printed and judged in one place:
/// `tick <= max(tickBound * full, tickBaselineFactor * baseline) + floor`, every cell of a shape the
/// seam accepts alike (Phase 448 retired the named exceptions, DECISIONS.md D27; a declined shape is
/// `judgeDeclinedTick`'s, Phase 459). Answers the failure line for a red cell, `None`
/// for a green one.
///
/// Phase 605 — `reading` is the tick (`f`) against the full evaluation (`g`) from `pairedReading`: the
/// full evaluation is its best figure and the tick is the pair estimator times it, so the condition and
/// every factor in it are as they were, and only the estimator moved.
let private judgeCorpusTick (kind: string) (node: string) (rows: int) (reading: PairReading) : string option =
    let fullMs = reading.GBestMs
    let tickMs = reading.Ratio * fullMs
    let floorMs = tickFloorMs ()
    let ratioMs = tickBound * fullMs

    let allowedMs, shown, note =
        match tickBaselineAllowanceMs kind node rows with
        | Ok b ->
            max ratioMs b,
            sprintf "max(x%.1f full = %.3f ms, x%.1f baseline = %.3f ms)" tickBound ratioMs tickBaselineFactor b,
            None
        | Error why ->
            ratioMs,
            sprintf "max(x%.1f full = %.3f ms, x%.1f baseline = NONE)" tickBound ratioMs tickBaselineFactor,
            Some why

    printfn
        "  [%s tick] %-26s @ %6d: tick %8.3f ms vs full %8.3f ms (x%.2f pair median, best tick %.3f ms; allowed %s + floor %.3f ms)"
        (if kind = "edit" then "corpus" else kind)
        node
        rows
        tickMs
        fullMs
        reading.Ratio
        reading.FBestMs
        shown
        floorMs

    note |> Option.iter (printfn "  [tick baseline] %s")

    if tickMs > allowedMs + floorMs then
        Some(
            sprintf
                "%s %s @ %d: tick %.3f ms against %s + %.3f ms%s"
                kind
                node
                rows
                tickMs
                shown
                floorMs
                (match note with
                 | Some n -> " - " + n
                 | None -> "")
        )
    else
        None

/// Phase 605 — the overhead a declined tick may add to its diff and reference evaluation on the clock,
/// as a fraction of them: the quiet spread of the same-work comparison, measured (docs/incremental-
/// evaluation.md, "The clock leg reads red only for a regression"). What a declined tick DOES is a
/// count, in the main suite ("a declined tick does the work its decline names, and no more"); this is
/// what is left on the clock, an overhead the decline itself adds that no count sees (Phase 459's
/// pipeline walk was one: x1.24 to x1.33).
let private declinedOverheadBound = 0.10

/// Phase 459 (operator ruling 2026-10-14, DECISIONS.md D33), Phase 605 — the condition for one corpus
/// cell of a shape the seam DECLINES (`refreshDeclinedShapes`). `declined` is what a declined refresh
/// is, the diff followed by the reference evaluation the refresh falls back to
/// (`DataFrame.evalPreparedCounted`, the kernel set the refresh runs on, over the same fresh source the
/// tick is handed), timed beside the tick in one interleaved window (`pairedReading`). A declined tick
/// cannot be cheaper than recomputing, by design, so `tickBound` (maintaining no dearer than 1.6
/// recomputations) is not its claim. Phase 459 held the tick to `declined + floor`, which compared two
/// timings of one piece of work against a margin under 1% at 100,000 rows, below their run-to-run
/// spread; Phase 605 states the claim as the overhead it is: the pair estimator at most
/// `1 + declinedOverheadBound`, plus the floor for the cells too short for a ratio to mean anything.
/// Answers the failure line for a red cell, `None` for a green one.
let private judgeDeclinedTick (kind: string) (node: string) (rows: int) (reading: PairReading) : string option =
    let declinedMs = reading.GBestMs
    let tickMs = reading.Ratio * declinedMs
    let floorMs = tickFloorMs ()
    let allowedMs = (1.0 + declinedOverheadBound) * declinedMs + floorMs

    printfn
        "  [%s tick] %-26s @ %6d: tick %8.3f ms vs diff + reference %8.3f ms (x%.2f pair median, best tick %.3f ms; declined by the seam: allowed x%.2f diff + reference + floor %.3f ms)"
        (if kind = "edit" then "corpus" else kind)
        node
        rows
        tickMs
        declinedMs
        reading.Ratio
        reading.FBestMs
        (1.0 + declinedOverheadBound)
        floorMs

    if tickMs > allowedMs then
        Some(
            sprintf
                "%s %s @ %d: a declined tick cost %.3f ms (x%.2f) against x%.2f the %.3f ms its diff and reference evaluation cost + %.3f ms floor"
                kind
                node
                rows
                tickMs
                reading.Ratio
                (1.0 + declinedOverheadBound)
                declinedMs
                floorMs
        )
    else
        None

/// Phase 371 — the kernels the full evaluation runs on when a tick is held against it: the native
/// member at ONE thread. Its comparisons and selection are the native member's vectors, so the
/// arithmetic is the host's; its morsels run in order on the caller's thread (the portable runner),
/// and it never partitions (`nativeFrom` at a threshold no frame reaches), so the sort, the top-n
/// and the window run their sequential paths. Same answers as every member; the suite holds them so.
///
/// Operator ruling 2026-10-04 (Phase 344's deferred task, `DECISIONS.md` D8 item 3, option A): the
/// tick bound compares the incremental tick with the evaluation it replaces AT ONE THREAD. What the
/// bound has always protected is that maintaining a result is not dearer than recomputing it on the
/// same footing; once the full evaluation ran its sort, top-n and filter morsels across the
/// machine's cores the ratio measured the core count rather than the seam (the parallel top-n read 1.74 to 2.04 against 1.6 in Phase 344 and was held back for it).
/// `tickBound` and `tickFloorMs` did not move.
/// Since Phase 343 the set is the package's own `Kernels.oneThread`, which a pipeline running
/// alongside others in a batch evaluates through.
let private oneThread: KernelSet = Kernels.oneThread

/// The full evaluation a tick is held against (Phase 371): the planned evaluator, boundary in and
/// out included as `evalPipelineInEnv` pays it, on `oneThread`.
let private fullAtOneThread (env: Map<string, Cell>) (p: Transform list) (t: Table) : Result<Table, EvalError> =
    DataFrame.evalPreparedCountedWith oneThread DataFrame.noResolve env p (DataFrame.prepare t)
    |> Result.map fst

/// The two corpus tick cases' timing and verdict for one cell: a shape the seam accepts is held by
/// `judgeCorpusTick` against the one-thread full evaluation (Phase 371); a shape it declines by
/// `judgeDeclinedTick` against its diff and reference evaluation (Phase 459), timed beside the tick.
let private judgeCorpusCell
    (kind: string)
    (nd: CorpusNode)
    (rows: int)
    (w: RowIdentity<'Id>)
    (before: Table)
    (after: Table)
    (p: Transform list)
    (tick: unit -> unit)
    : string option =
    if List.contains nd.Name refreshDeclinedShapes then
        // What the declined refresh does after the diff: prepare the source it is handed and evaluate
        // the pipeline over it (`Incremental.runReference`). A fresh table object, as the tick's is.
        let declined () =
            let a = { after with Columns = after.Columns }
            Delta.diff w before a |> ok |> ignore

            DataFrame.evalPreparedCounted DataFrame.noResolve nd.Env p (DataFrame.prepare a)
            |> ok
            |> ignore

        judgeDeclinedTick kind nd.Name rows (pairedReading tick declined)
    else
        // Phase 605 — the tick and the full evaluation in interleaved pairs, as the declined shapes
        // were already measured: each side read in its own five-sample window let a load that arrived
        // between the two move the ratio while every calibration reading stayed flat.
        judgeCorpusTick
            kind
            nd.Name
            rows
            (pairedReading tick (fun () -> fullAtOneThread nd.Env p after |> ok |> ignore))

/// Raised by a clock case that stayed saturated past its budget: NOT an assertion failure, so it is
/// never read as a timing red, and the entry point turns it into the leg's distinct exit code.
exception MachineSaturated of string

/// Raised by a clock case that judges many CELLS in one window (the corpus tick cases): the cells red
/// in this attempt, each as (a key naming the cell, the line that says why). The key carries no
/// measured figure, so the same cell has the same key on every attempt.
exception ClockCellsRed of (string * string) list

/// Phase 449 (operator ruling 2026-10-13, the sixth): a clock case's verdict over its counted
/// attempts, each given as the set of cells red in it (empty for a green attempt). The case is red
/// only when the SAME cell is red on all `clockAttempts` counted attempts: the cells red on every
/// attempt so far are the intersection, and the case is green as soon as that is empty. Different
/// cells red on different attempts is green, because a regression is red every time in the cell it
/// reached, while a loaded window or a noisy cell is not. A case with one assertion is one cell, so
/// its verdict is the rule it always had. `None` means not yet decided: fewer than `clockAttempts`
/// counted attempts, all red in some common cell.
let clockCellVerdict (attempts: Set<string> list) : ClockVerdict option =
    match attempts with
    | [] -> None
    | _ when Set.isEmpty (Set.intersectMany attempts) -> Some ClockGreen
    | _ when List.length attempts >= clockAttempts -> Some ClockRed
    | _ -> None

let mutable private legDiscardedSeconds = 0.0

/// A clock case (Phase 282, Phase 285): `body` runs in a WINDOW bracketed by calibration readings.
///
/// - A saturated window is INCONCLUSIVE: logged with its readings, retried after a back-off, and
///   never counted as an attempt, whatever the body said — a green under load is no more a verdict
///   than a red, because load can deflate a ratio's denominator as easily as inflate its numerator.
/// - An unsaturated window counts. The case fails only when the same cell is red on all
///   `clockAttempts` counted attempts (`clockCellVerdict`, Phase 449). A body that asserts once is one
///   cell; a body that judges many raises `ClockCellsRed` naming the cells red in that attempt.
/// - Past `Calibration.maxDiscarded` saturated windows (or the leg-wide budget), the case raises
///   `MachineSaturated`: no verdict, and the gate is not green.
///
/// Only an assertion failure (or `ClockCellsRed`) is a timing verdict; anything else (an evaluation
/// error) is a defect and fails at once. A correctness assertion inside `body` is retried with it,
/// harmlessly: it is deterministic, so it fails every counted attempt.
let private clockCase (name: string) (body: unit -> unit) : Test =
    testCase name
    <| fun _ ->
        clockRuns <- clockRuns + 1

        let record counted discarded verdict =
            clockOutcomeLog.Add
                { Name = name
                  Counted = counted
                  Discarded = discarded
                  Verdict = verdict }

        // `reds`: the red-cell set of each counted attempt so far, newest first.
        let rec window (counted: int) (discarded: int) (reds: Set<string> list) =
            printfn "  [clock] %s: attempt %d of %d" name (counted + 1) clockAttempts
            let started = Stopwatch.StartNew()
            Calibration.openWindow ()

            let result =
                try
                    body ()
                    Ok()
                with
                | :? AssertException as e -> Error [ name, e.Message.Trim() ]
                | ClockCellsRed cells -> Error cells
                | _ ->
                    Calibration.closeWindow () |> ignore
                    record counted discarded ClockErrored
                    reraise ()

            let readings, b = Calibration.closeWindow ()
            let shown = readings |> List.map (sprintf "%.3f") |> String.concat ", "

            if Calibration.saturated b readings then
                let discarded = discarded + 1

                let said =
                    match result with
                    | Ok() -> "green"
                    | Error _ -> "red"

                printfn
                    "  [clock] %s: window SATURATED, discarded (it read %s; not counted; %.1f s) - calibration [%s] ms against baseline %.3f ms, k %.2f"
                    name
                    said
                    started.Elapsed.TotalSeconds
                    shown
                    b
                    Calibration.k

                if
                    discarded >= Calibration.maxDiscarded
                    || legDiscardedSeconds >= Calibration.legBudgetSeconds
                then
                    record counted discarded ClockSaturated

                    raise (
                        MachineSaturated(
                            sprintf
                                "machine saturated, no verdict: %s - %d window(s) discarded as saturated, %d counted attempt(s)"
                                name
                                discarded
                                counted
                        )
                    )

                let pause = Calibration.backoffMs discarded
                printfn "  [clock] %s: backing off %d ms before the next window" name pause
                System.Threading.Thread.Sleep pause

                legDiscardedSeconds <- legDiscardedSeconds + started.Elapsed.TotalSeconds + float pause / 1000.0

                window counted discarded reds
            else
                let counted = counted + 1

                printfn
                    "  [clock] %s: window counted (%.1f s) - calibration [%s] ms against baseline %.3f ms"
                    name
                    started.Elapsed.TotalSeconds
                    shown
                    b

                let cells =
                    match result with
                    | Ok() -> []
                    | Error cells -> cells

                let reds = (cells |> List.map fst |> Set.ofList) :: reds

                for _, why in cells do
                    printfn "  [clock] %s: attempt %d red: %s (calibration [%s] ms)" name counted why shown

                match clockCellVerdict reds with
                | Some ClockGreen ->
                    if counted > 1 || discarded > 0 then
                        printfn "  [clock] %s: green on attempt %d (no cell red on every counted attempt)" name counted

                    record counted discarded ClockGreen
                | Some _ ->
                    let still = Set.intersectMany reds
                    record counted discarded ClockRed

                    failtestf
                        "%s: red on all %d counted attempts in the same cell(s) - %s"
                        name
                        counted
                        (cells
                         |> List.filter (fun (key, _) -> Set.contains key still)
                         |> List.map snd
                         |> String.concat "; ")
                | None -> window counted discarded reds

        window 0 0 []

// `testSequenced`, not `testList` alone: every case here measures the clock, and Expecto runs a
// suite in parallel by default, so an unsequenced timing family measures whatever else the runner
// happened to schedule beside it. That is not merely noise — it is noise that grows with the
// machine's core count, which is the one axis a gate must not be sensitive to. Since Phase 282 the
// leg is also its own process, so there is nothing else in it to schedule.
let clockTests =
    testSequenced
    <| testList
        "Clock"
        [ clockCase "the reference evaluator is linear in the row count"
          <| fun _ ->
              let _, _, r =
                  scaling "DataFrame.evalPipeline" (fun t -> DataFrame.evalPipeline pipeline t |> ok |> ignore)

              Expect.isLessThan
                  r
                  ratioBound
                  "ten times the rows must not cost thirty times the time — a per-row list walk does"

          clockCase "Delta.diff is linear in the row count"
          <| fun _ ->
              let _, _, r =
                  // Phase 282 — a FRESH `before` per sample. Since Phase 273 `Delta.diff` reads back the
                  // keys it minted for a table object it has met, so diffing the same `t` every sample
                  // timed the `after` side alone: a per-row list walk injected into the `before` loop
                  // scored a linear 18.8 here. A fresh record over the same columns is a table the
                  // diff has never keyed, so both sides are measured.
                  scaling "Delta.diff" (fun t ->
                      Delta.diff idw { t with Columns = t.Columns } (editOne t) |> ok |> ignore)

              Expect.isLessThan r ratioBound "the diff reads every row's cells — once each, not once per row"

          clockCase "the incremental refresh is linear in the row count"
          <| fun _ ->
              let _, _, r =
                  scaling "Incremental.refreshOn" (fun t ->
                      let after = editOne t
                      let state = ok (Incremental.primeOn idw pipeline t)
                      let delta = ok (Delta.diff idw t after)
                      Incremental.refreshOn idw pipeline state delta after |> ok |> ignore)

              Expect.isLessThan r ratioBound "the refresh inherits the source scan — it must inherit a linear one"

          clockCase "a restricted refresh beats the full evaluation on the clock"
          <| fun _ ->
              // The claim the seam exists to make, and the one the footprint instrument cannot
              // state: evaluating one row expression instead of twenty thousand must SHOW as time.
              // The priming and the diff are excluded deliberately — they are what a caller pays
              // once and on the change respectively, not what the refresh itself costs.
              //
              // Measured on the COSTLY pipeline. That is the phase's finding rather than a
              // convenience: with a one-comparison predicate the seam is still slower than the
              // full evaluation after the quadratic is gone, because its per-row bookkeeping
              // outweighs the row expression it avoids. The trivial-pipeline figure is measured
              // and printed below beside this one, so the gate carries the counter-example it
              // deliberately does not assert.
              let compare (label: string) (p: Transform list) =
                  let before = build large
                  let after = editOne before
                  let state = ok (Incremental.primeOn idw p before)
                  let delta = ok (Delta.diff idw before after)

                  // The answers must agree before their costs are worth comparing: a refresh that
                  // returned something else would be cheap for an uninteresting reason.
                  let refreshed = ok (Incremental.refreshOn idw p state delta after)
                  Expect.equal (Ok(Incremental.result refreshed)) (DataFrame.evalPipeline p after) "refresh = reference"

                  // Phase 605 — the pair estimator (`pairedReading`).
                  let reading =
                      pairedReading (fun () -> Incremental.refreshOn idw p state delta after |> ok |> ignore) (fun () ->
                          DataFrame.evalPipeline p after |> ok |> ignore)

                  let fullMs = reading.GBestMs
                  let refreshMs = reading.Ratio * fullMs

                  printfn
                      "  [scaling] %-28s refresh %7.2f ms vs full %7.2f ms (x%.2f pair median, best refresh %.2f ms) @ %d"
                      label
                      refreshMs
                      fullMs
                      reading.Ratio
                      reading.FBestMs
                      large

                  refreshMs, fullMs

              let trivialRefresh, trivialFull = compare "one-comparison predicate" pipeline
              let costlyRefresh, costlyFull = compare "16-level row expression" costlyPipeline

              // Phase 208 asserted a WIN here for both pipelines; Phases 265 and 270 made the full
              // evaluation faster and the one-comparison case a bounded loss (`cheapRefreshLossBound`,
              // three and then four). Phase 274 retired that bound into the table-fed tick family
              // below, which holds the refresh AND the diff within `tickBound` of the full evaluation
              // for this pipeline; the one-comparison figure is still printed here.
              ignore (trivialRefresh, trivialFull)

              Expect.isLessThan
                  costlyRefresh
                  costlyFull
                  "one edited row of twenty thousand must cost less than re-evaluating all of them"

          // ================= Phase 207 — the top-N board =================

          clockCase "a top-N refresh is linear in the row count"
          <| fun _ ->
              let _, _, r =
                  scaling "Incremental top-N refresh" (fun t ->
                      let after = editOne t
                      let state = ok (Incremental.primeOn idw topNPipeline t)
                      let delta = ok (Delta.diff idw t after)
                      Incremental.refreshOn idw topNPipeline state delta after |> ok |> ignore)

              // It lands at about 46 against the bound of 100, which is the highest figure in this
              // family and is structurally explained rather than slack: the measurement primes as
              // well as refreshes, and a prime SORTS the whole frame, so the expectation here is
              // n log n and not n — 20,000 log 20,000 over 1,000 log 1,000 is 28.6 before the keyed
              // maps' own growth is counted. Do not tighten the bound to fit it; the separation
              // this family exists to make is from FOUR HUNDRED.
              Expect.isLessThan r ratioBound "admitting the limit must not add a third quadratic class to the walk"

          clockCase "a top-N refresh beats the full evaluation on the clock"
          <| fun _ ->
              // The claim the admission was asked for: a top-10 board over a live table should not
              // re-sort and re-filter twenty thousand rows because one of them moved.
              //
              // It is asserted on the COSTLY pipeline for the reason Phase 206 measured and this
              // phase re-measured rather than inherited: the seam's per-row bookkeeping does not
              // shrink when the row expression does. The trivial-predicate figure is measured and
              // printed beside it, unasserted, so the gate carries its own counter-example — and on
              // THIS shape the two figures are worth reading together, because a top-N full
              // evaluation sorts the whole frame while the refresh merges into an order it already
              // holds, which is a saving `Filter > GroupBy` had no equivalent of.
              let compare (label: string) (p: Transform list) =
                  let before = build large
                  let after = editOne before
                  let state = ok (Incremental.primeOn idw p before)
                  let delta = ok (Delta.diff idw before after)

                  let refreshed = ok (Incremental.refreshOn idw p state delta after)
                  Expect.equal (Ok(Incremental.result refreshed)) (DataFrame.evalPipeline p after) "refresh = reference"

                  Expect.equal (Table.rowCount (Incremental.result refreshed)) 10 "and it is a top-10 board"

                  // Phase 605 — the pair estimator (`pairedReading`).
                  let reading =
                      pairedReading (fun () -> Incremental.refreshOn idw p state delta after |> ok |> ignore) (fun () ->
                          DataFrame.evalPipeline p after |> ok |> ignore)

                  let fullMs = reading.GBestMs
                  let refreshMs = reading.Ratio * fullMs

                  printfn
                      "  [scaling] %-28s refresh %7.2f ms vs full %7.2f ms (x%.2f pair median, best refresh %.2f ms) @ %d"
                      label
                      refreshMs
                      fullMs
                      reading.Ratio
                      reading.FBestMs
                      large

                  refreshMs, fullMs

              let trivialRefresh, trivialFull = compare "top-N, one comparison" topNPipeline

              let costlyRefresh, costlyFull =
                  compare "top-N, 16-level expression" costlyTopNPipeline

              // Phase 208 asserted a win here; Phases 267 and 269 made the full evaluation (the fused
              // top-n since 269) faster and the one-comparison case a bounded loss
              // (`topNRefreshLossBound`, five). Phase 274 retired that bound into the table-fed tick
              // family below, which holds this pipeline's refresh AND diff within `tickBound` of the
              // fused top-n; the one-comparison figure is still printed here.
              ignore (trivialRefresh, trivialFull)

              Expect.isLessThan
                  costlyRefresh
                  costlyFull
                  "a top-10 refresh over one edited row of twenty thousand must cost less than recomputing the board"

          // ================= Phase 202 — the steps after a maintained group-by =================

          clockCase "a group-tail refresh is linear in the row count"
          <| fun _ ->
              // The obligation this phase inherits rather than chooses: Phase 206 cleared two
              // quadratic classes out of this seam and recorded a third it did not close, so a
              // widening that routes MORE pipelines onto the restricted path must not add a fourth.
              //
              // The tail's own work is bounded by the GROUP count, which `build` holds at seventeen
              // whatever the source size, so this case is measuring that the tail did not make the
              // source scan worse — which is the only way it could go quadratic.
              let _, _, r =
                  scaling "Incremental.refreshOn (tail)" (fun t ->
                      let after = editOne t
                      let state = ok (Incremental.primeOn idw groupTailPipeline t)
                      let delta = ok (Delta.diff idw t after)
                      Incremental.refreshOn idw groupTailPipeline state delta after |> ok |> ignore)

              Expect.isLessThan r ratioBound "the group tail must not put a third quadratic class back"

          clockCase "a group-tail refresh, measured against the full evaluation"
          <| fun _ ->
              // Measured and reported UNFLATTERINGLY, on the terms Phase 206 set: the trivial
              // predicate is the shape where this seam LOSES, because its per-source-row
              // string-keyed bookkeeping does not shrink when the row expression does. That figure
              // is printed and NOT asserted on — asserting it would be asserting a claim the
              // measurement does not support, and hiding it would be worse.
              //
              // What IS asserted is the costly shape, which is the claim the seam actually makes.
              let compare (label: string) (p: Transform list) =
                  let before = build large
                  let after = editOne before
                  let state = ok (Incremental.primeOn idw p before)
                  let delta = ok (Delta.diff idw before after)

                  let refreshed = ok (Incremental.refreshOn idw p state delta after)
                  Expect.equal (Ok(Incremental.result refreshed)) (DataFrame.evalPipeline p after) "refresh = reference"

                  match (Incremental.footprint refreshed).Recompute with
                  | GroupsRecomputed _ -> ()
                  | other -> failtestf "%s: expected a maintained-group refresh, got %A" label other

                  // Phase 605 — the pair estimator (`pairedReading`).
                  let reading =
                      pairedReading (fun () -> Incremental.refreshOn idw p state delta after |> ok |> ignore) (fun () ->
                          DataFrame.evalPipeline p after |> ok |> ignore)

                  let fullMs = reading.GBestMs
                  let refreshMs = reading.Ratio * fullMs

                  printfn
                      "  [scaling] %-28s refresh %7.2f ms vs full %7.2f ms (x%.2f pair median, best refresh %.2f ms) @ %d"
                      label
                      refreshMs
                      fullMs
                      reading.Ratio
                      reading.FBestMs
                      large

                  refreshMs, fullMs

              let trivialRefresh, trivialFull =
                  compare "group-tail, one comparison" groupTailPipeline

              let costlyRefresh, costlyFull =
                  compare "group-tail, 16-level expression" costlyGroupTailPipeline

              // Phase 208 asserted a win here (pre-208 at 20,000 rows: refresh 69.8 ms vs full
              // 19.7 ms; after, 10.4 ms vs 16.7 ms). Phase 265 made the full evaluation faster and the
              // one-comparison case a bounded loss under `cheapRefreshLossBound`; Phase 274 retired
              // that bound into the table-fed tick family below, which holds this pipeline's refresh
              // AND diff within `tickBound` of the full evaluation. The figure is still printed here.
              ignore (trivialRefresh, trivialFull)

              Expect.isLessThan
                  costlyRefresh
                  costlyFull
                  "a Having over one edited row of twenty thousand must cost less than recomputing it"

          // ================= Phase 263 — resolved column indices =================

          clockCase "a step's cost does not depend on WHICH column it names"
          <| fun _ ->
              // The evaluator used to look a `Col` up by NAME on every row it evaluated, then walk
              // the row list to that index — and the sort comparator did both for every key on
              // every comparison. Each is linear in the column's POSITION, so on a wide table the
              // same pipeline cost more the further right the column it named sat. Phase 263
              // resolves each step's names to indices once and holds rows as arrays, so the
              // position is a single load. This case states that as a ratio between the SAME
              // pipeline over the first column and over the last one of a wide table: every other
              // cost (the transposes, the filter's arithmetic, the sort's comparisons) is identical
              // between the two, so the ratio isolates what the name lookup costs.
              //
              // Measured on this table in a Release build, the pre-263 evaluator against this one:
              // before, first 67.5 ms and last 264.0 ms, ratio 3.9 (red); after, first 40.6 ms and
              // last 34.5 ms, ratio 0.85. The bound of 2 sits about twice below the first figure and
              // twice above the second.
              let width = 200
              let rows = 2_000
              let names = [ for c in 0 .. width - 1 -> "c" + string c ]

              let wide: Table =
                  { Schema = names |> List.map (fun n -> Field.create n IntType)
                    Columns =
                      names
                      |> List.map (fun n ->
                          KitColumn.create n IntType [ for i in 0 .. rows - 1 -> Int((i * 7919) % rows) ]) }

              // A row expression that names the column 129 times (the costly cases' chain, sixty-four
              // levels deep and rebuilt over `name`) and a sort keyed on it: the two places the lookup
              // was paid per row and per comparison. Each level adds one, so every row passes. The
              // depth is what makes the lookup, rather than the transposes, the measured term.
              let over (name: string) : Transform list =
                  let rec nest n e =
                      if n = 0 then
                          e
                      else
                          nest
                              (n - 1)
                              (Binary(
                                  Sub,
                                  Binary(Add, e, Binary(Add, Col name, Lit(Int 2))),
                                  Binary(Add, Col name, Lit(Int 1))
                              ))

                  [ Filter(Binary(Ge, nest 64 (Col name), Lit(Int -1)))
                    Transform.sortBy [ name, Asc ] ]

              let first = List.head names
              let last = List.last names

              // Same answer shape either way — the case is about cost, but a pipeline that errored
              // out early would flatter whichever side it hit.
              for name in [ first; last ] do
                  Expect.equal
                      (Table.rowCount (ok (DataFrame.evalPipeline (over name) wide)))
                      rows
                      "the pipeline keeps every row"

              let firstMs =
                  bestMs 5 (fun () -> DataFrame.evalPipeline (over first) wide |> ok |> ignore)

              let lastMs =
                  bestMs 5 (fun () -> DataFrame.evalPipeline (over last) wide |> ok |> ignore)

              let r = if firstMs <= 0.0 then infinity else lastMs / firstMs

              printfn
                  "  [scaling] %-28s first %7.2f ms vs last %7.2f ms @ %d x %d   ratio %6.2f"
                  "column position"
                  firstMs
                  lastMs
                  rows
                  width
                  r

              Expect.isLessThan
                  r
                  2.0
                  "naming the last of two hundred columns must not cost several times naming the first"

          // ================= Phase 264 — the hash join and the one-pass pivot =================

          clockCase "a join is linear in the row count"
          <| fun _ ->
              // Two tables of `n` rows on one integer key, overlapping by half, joined Outer: half the
              // left rows match one right row each, the other half match none, and half the right
              // rows are unmatched — so both the probe and the right-only pass are exercised and the
              // output stays linear (one and a half times `n` rows). The nested loop the hash join
              // replaced filtered the whole right frame per left row and then scanned the whole left
              // frame per right row: quadratic, whatever the output size.
              //
              // Measured in a Release build, the pre-264 evaluator against this one: before, 9.14 ms
              // at 250 rows and 3806 ms at 5,000, ratio 416.5 (red, a quadratic's signature); after,
              // 0.40 ms and 9.7 ms, ratio 24.5.
              let side (n: int) (offset: int) (payload: string) : Table =
                  { Schema = [ Field.create "k" IntType; Field.create payload IntType ]
                    Columns =
                      [ KitColumn.create "k" IntType [ for i in 0 .. n - 1 -> Int(i + offset) ]
                        KitColumn.create payload IntType [ for i in 0 .. n - 1 -> Int i ] ] }

              let joinOf (n: int) =
                  let left = side n 0 "l"
                  let pipeline = [ Join(Embedded(side n (n / 2) "r"), [ "k", "k" ], Outer) ]
                  fun () -> DataFrame.evalPipeline pipeline left |> ok

              Expect.equal
                  (Table.rowCount (joinOf joinSmall ()))
                  (joinSmall + joinSmall / 2)
                  "matched, left-only and right-only rows all present"

              let r =
                  scalingAt "DataFrame join (outer)" joinSmall joinLarge (fun n -> joinOf n >> ignore)

              Expect.isLessThan r ratioBound "a join must not compare every left row with every right row"

          clockCase "a pivot is linear in the row count"
          <| fun _ ->
              // `n` rows over `n / 10` index groups and ten on-values: the group count grows with
              // the table, which is exactly where the per-pair scan the one-pass pivot replaced was
              // quadratic — it filtered all `n` rows for each of the (n / 10) x 10 pairs.
              //
              // Measured in a Release build, the pre-264 evaluator against this one: before, 2.00 ms
              // at 250 rows and 768 ms at 5,000, ratio 384.8 (red); after, 0.26 ms and 4.4 ms, ratio
              // about 17.
              let src (n: int) : Table =
                  { Schema =
                      [ Field.create "g" IntType
                        Field.create "o" StringType
                        Field.create "v" IntType ]
                    Columns =
                      [ KitColumn.create "g" IntType [ for i in 0 .. n - 1 -> Int(i % (n / 10)) ]
                        KitColumn.create "o" StringType [ for i in 0 .. n - 1 -> Str("o" + string (i % 10)) ]
                        KitColumn.create "v" IntType [ for i in 0 .. n - 1 -> Int i ] ] }

              let pivotOf (n: int) =
                  let t = src n

                  let pipeline =
                      [ Pivot
                            { Index = [ "g" ]
                              On = "o"
                              Values = "v"
                              Agg = Sum } ]

                  fun () -> DataFrame.evalPipeline pipeline t |> ok

              Expect.equal (Table.rowCount (pivotOf joinSmall ())) (joinSmall / 10) "one row per index group"

              let r =
                  scalingAt "DataFrame pivot" joinSmall joinLarge (fun n -> pivotOf n >> ignore)

              Expect.isLessThan r ratioBound "a pivot must not scan the frame once per (group, on-value) pair"

          // ================= Phase 265 — grouping and distinct on one cell comparer =================

          clockCase "a group-by over n distinct keys is linear in the row count"
          <| fun _ ->
              // Every row its own group: the high-cardinality end, where the partition's own cost is
              // the whole cost. The pre-265 partition minted two strings per key cell and inserted the
              // token list into a persistent map (n log n, each comparison walking two string lists);
              // the comparer keys a hash table on the key cells themselves.
              //
              // Measured in a Release build, the pre-265 evaluator against this one: before, 1.04 ms
              // at 1,000 rows and 60.7 ms at 20,000, ratio 58.5; after, about 0.27 ms and 16 to 19 ms,
              // ratio 60 to 73 (a Debug build, the gate's, 46 to 61). The shape was already n log n
              // and passes either way, so this case is a guard rather than a discriminator of the
              // change. The ratio sits ABOVE a pure linear 20 for a reason worth knowing: with every
              // row its own group, the per-group output and aggregate garbage outgrows the young
              // generation between the two sizes and is promoted. Run with a young generation large
              // enough to hold it, the same build costs about 360 ns a row at 5,000 and at 20,000
              // rows alike, and 20,000 to 40,000 rows doubles the time: linear, with a collector
              // constant that only the larger leg pays.
              let src (n: int) : Table =
                  { Schema = [ Field.create "k" StringType; Field.create "v" IntType ]
                    Columns =
                      [ KitColumn.create "k" StringType [ for i in 0 .. n - 1 -> Str("k" + string i) ]
                        KitColumn.create "v" IntType [ for i in 0 .. n - 1 -> Int(i % 100) ] ] }

              let groupOf (n: int) =
                  let t = src n

                  let pipeline =
                      [ GroupBy(
                            [ "k" ],
                            [ { Name = "s"
                                Fn = Sum
                                Of = "v"
                                Weight = None }
                              { Name = "n"
                                Fn = Count
                                Of = "v"
                                Weight = None } ]
                        ) ]

                  fun () -> DataFrame.evalPipeline pipeline t |> ok

              Expect.equal (Table.rowCount (groupOf small ())) small "one row per distinct key"

              let r =
                  scalingAt "DataFrame group-by (n keys)" small large (fun n -> groupOf n >> ignore)

              Expect.isLessThan r ratioBound "a group-by must stay linear or n-log-n in its key count"

          clockCase "a distinct is linear in the row count"
          <| fun _ ->
              // Every distinct row twice, over a string and an integer column, so half the rows are
              // found already seen and half are new: both halves of the membership test are timed.
              //
              // Measured in a Release build, the pre-265 evaluator against this one: before, 0.44 ms
              // at 1,000 rows and 19.7 ms at 20,000, ratio 45.0 (a persistent set of token lists);
              // after, 0.07 ms and 1.6 ms, ratio about 23.
              let src (n: int) : Table =
                  { Schema = [ Field.create "k" StringType; Field.create "v" IntType ]
                    Columns =
                      [ KitColumn.create "k" StringType [ for i in 0 .. n - 1 -> Str("k" + string (i % (n / 2))) ]
                        KitColumn.create "v" IntType [ for i in 0 .. n - 1 -> Int((i % (n / 2)) % 100) ] ] }

              let distinctOf (n: int) =
                  let t = src n
                  fun () -> DataFrame.evalPipeline [ Distinct ] t |> ok

              Expect.equal (Table.rowCount (distinctOf small ())) (small / 2) "each distinct row kept once"

              let r = scalingAt "DataFrame distinct" small large (fun n -> distinctOf n >> ignore)

              Expect.isLessThan r ratioBound "a distinct must stay linear or n-log-n in its row count"

          // ================= Phase 274 — the table-fed tick, held (272.t3) =================

          clockCase
              "the table-fed tick costs at most 1.6 times the full evaluation it replaces plus a fixed per-call floor"
          <| fun _ ->
              // What a table-fed caller pays per tick — `Delta.diff` plus the refresh — against the
              // full evaluation of the new source, for a ONE-ROW edit, on the three one-comparison
              // pipelines above (the cheapest full evaluations this family has, so the hardest case
              // for the seam), at each size, the ratio taken within one interleaved reading (Phase 605).
              //
              // Phase 272 printed this unasserted as the counter-example to the claim; Phase 273
              // removed two of the tick's three key mintings; Phase 274 rewrote the refresh's
              // bookkeeping over columns and asserts it. RED on the pre-274 tree in this Debug build
              // (log in the phase's run scratch, figures in docs/incremental-evaluation.md): the
              // one-`Work`-record-per-row refresh alone cost several full evaluations at 20,000 and
              // 100,000 rows. The Release tables, every corpus node, both hosts, are in the doc.
              //
              // Phase 321 re-measures the bar with DECIMAL keys: the identity, the grouping key and
              // the summed measure decimal (`buildDecimal`), on the two group-by shapes, held to the
              // same bound — no separate allowance for a decimal key.
              //
              // Phase 371 (operator ruling 2026-10-04): the full evaluation runs at ONE thread
              // (`oneThread`), the tick unchanged — like with like, so the ratio measures the seam
              // and not the core count. The bound and the floor did not move.
              for n in [ small; large; 100_000 ] do
                  for label, p, mk in
                      [ "tick: filter > groupBy", pipeline, build
                        "tick: filter > sort > limit", topNPipeline, build
                        "tick: group tail", groupTailPipeline, build
                        "tick: decimal filter > groupBy", pipeline, buildDecimal
                        "tick: decimal group tail", groupTailPipeline, buildDecimal ] do
                      let before = mk n
                      let after = editOne before
                      let state = ok (Incremental.primeOn idw p before)

                      // The tick a caller pays (Phase 273): the prior source is the one the state
                      // last evaluated (its keys were minted when it was, and are read back), the
                      // new one a table nothing has keyed yet — a fresh object per sample, so no
                      // sample reads the previous sample's keys for it.
                      let tick () =
                          let a = { after with Columns = after.Columns }
                          let d = ok (Delta.diff idw before a)
                          ok (Incremental.refreshOn idw p state d a)

                      Expect.equal
                          (Ok(Incremental.result (tick ())))
                          (DataFrame.evalPipeline p after)
                          "the tick answers what the reference answers"

                      // Phase 371: the full evaluation at one thread (`oneThread`), answering the same.
                      Expect.equal
                          (fullAtOneThread Map.empty p after)
                          (DataFrame.evalPipeline p after)
                          "the one-thread full evaluation answers what the reference answers"

                      // Phase 605 — the pair estimator (`pairedReading`): the tick and the full
                      // evaluation alternately, the ratio the median of the per-round ratios, so both
                      // sides of it see the same machine state. Read as five tick samples and then
                      // five full ones, this cell at 100,000 rows read x2.12, x1.69 and x1.70 under a
                      // load the calibration did not see, and x1.23 quiet.
                      let reading =
                          pairedReading (fun () -> tick () |> ignore) (fun () ->
                              fullAtOneThread Map.empty p after |> ok |> ignore)

                      let fullMs = reading.GBestMs
                      let tickMs = reading.Ratio * fullMs
                      let floorMs = tickFloorMs ()

                      printfn
                          "  [scaling] %-28s diff+refresh %7.2f ms vs full %7.2f ms (x%.2f pair median, best tick %.2f ms; bound x%.1f + floor %.3f ms) @ %d"
                          label
                          tickMs
                          fullMs
                          reading.Ratio
                          reading.FBestMs
                          tickBound
                          floorMs
                          n

                      // Phase 285: a calibration reading between cells, so a load that arrives in the
                      // middle of this case's window is seen rather than only its two ends.
                      Calibration.checkpoint ()

                      Expect.isLessThanOrEqual
                          tickMs
                          (tickBound * fullMs + floorMs)
                          (sprintf
                              "%s @ %d: a one-row tick (diff + refresh) must cost at most %.1f times the full evaluation it replaces plus the %.3f ms per-call floor"
                              label
                              n
                              tickBound
                              floorMs)

          // ================= Phase 283 — the tick on every corpus node =================

          clockCase
              "the table-fed tick on every corpus node costs at most 1.6 times the full evaluation, or 1.5 times its recorded pre-423 tick, or on a declined shape 1.1 times its diff and reference evaluation, plus a fixed per-call floor"
          <| fun _ ->
              // The case above holds the three `Scaling` pipelines; this one holds EVERY Phase 262
              // corpus node (the shapes the doc's tables measure) at 1,000, 20,000 and 100,000 rows,
              // at `tickBound`. The tick is the one a caller pays: the prior source is the one the
              // state last evaluated, the new one a fresh table object nothing has keyed. Both figures
              // from one interleaved reading (`pairedReading`, Phase 605), the ratio within it.
              //
              // Phase 283 landed this case under the operator's 2026-09-28 ruling: `lines`,
              // `filter > groupBy` and `filter > sort > limit` held at 2.5 on .NET, every other node
              // at 1.5. Green that way on the pre-phase tree (worst cell
              // `lines` at 100,000 rows, 1.60 in this Debug build) and red on all three attempts with
              // six extra key renders injected per row into the diff. The diff then paired rows by
              // the typed id and stopped rendering a key string per row, the three shapes came to at
              // most 1.25 here (1.3 in Release, see the doc), and the per-shape bound was retired:
              // every node is held to `tickBound`. Do not reinstate or raise a bound to pass this case;
              // a reading above it is an operator decision, reported with the figures.
              //
              // Phase 371 (operator ruling 2026-10-04, `DECISIONS.md` D8 item 3): the full evaluation
              // runs at ONE thread (`oneThread`), the tick unchanged. Phase 344's parallel top-n took
              // `filter > sort > limit` at 100,000 rows to 1.74 to 2.04 here against a parallel full
              // evaluation; the ruling kept the bound at 1.6 and made the comparison like with like,
              // so the ratio measures the seam and not the core count.
              //
              // Phase 439 (operator ruling 2026-10-12, `DECISIONS.md` D19): each cell is judged by
              // `judgeCorpusTick`, `tick <= max(tickBound * full, tickBaselineFactor * baseline) +
              // floor`, the baseline the cell's own pre-423 tick (`tickBaselines`). Phase 423 made the
              // full evaluation 2 to 5 times cheaper on `lines`, `window CumulSum` and `group-by
              // high-card` and the ratio alone read x2.4 to x4.5 there on ticks no dearer than before.
              //
              // Phase 459 (operator ruling 2026-10-14, `DECISIONS.md` D33): a shape the seam DECLINES
              // (`refreshDeclinedShapes`) refreshes by the full evaluation, so its tick is judged by
              // `judgeDeclinedTick`, `tick <= diff + reference evaluation + floor`, both timed in one
              // interleaved window. Held to 1.6 times the one-thread full it flapped by runner: the
              // `v0.39.0` publish read `append pivot @ 100000` at x1.79 to x1.82.
              //
              // Phase 605: every cell's two figures in interleaved pairs, judged by the median of the
              // per-round ratios (`pairedReading`); a declined cell's tick is held to 1.1 times its diff
              // and reference evaluation plus the floor (`declinedOverheadBound`), because what a
              // declined tick does is now counted in the main suite and the floor alone sat below the
              // spread of two timings of the same work.
              //
              // Every cell is measured and printed before any is asserted, so a red attempt still
              // leaves the whole table in the log.
              let failures = System.Collections.Generic.List<string * string>()

              for nd in corpusNodes do
                  for n in [ small; large; 100_000 ] do
                      let w = RowIdentity.byColumn nd.IdCol
                      let before = nd.Mk n
                      let after = setCell nd.EditCol (n / 2) nd.EditTo before
                      let p = nd.Pipe n
                      let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)

                      let tick () =
                          let a = { after with Columns = after.Columns }
                          let d = ok (Delta.diff w before a)
                          ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d a)

                      Expect.equal
                          (Ok(Incremental.result (tick ())))
                          (DataFrame.evalPipelineInEnv nd.Env p after)
                          (sprintf "%s @ %d: the tick answers what the reference answers" nd.Name n)

                      // Phase 371: the full evaluation at one thread (`oneThread`), answering the same.
                      Expect.equal
                          (fullAtOneThread nd.Env p after)
                          (DataFrame.evalPipelineInEnv nd.Env p after)
                          (sprintf
                              "%s @ %d: the one-thread full evaluation answers what the reference answers"
                              nd.Name
                              n)

                      let verdict =
                          judgeCorpusCell "edit" nd n w before after p (fun () -> tick () |> ignore)

                      // Phase 285: a calibration reading between cells (see the case above).
                      Calibration.checkpoint ()

                      verdict
                      |> Option.iter (fun why -> failures.Add((sprintf "edit %s @ %d" nd.Name n, why)))

              // Every cell red in this attempt, by name: the leg judges the case red only when the SAME
              // cell is red on all three counted attempts (`clockCellVerdict`, Phase 449).
              if failures.Count > 0 then
                  raise (ClockCellsRed(List.ofSeq failures))

          // ================= Phase 359 — the append tick on every corpus node =================

          clockCase
              "an append tick on every corpus node costs at most 1.6 times the full evaluation, or 1.5 times its recorded pre-423 tick, or on a declined shape 1.1 times its diff and reference evaluation, plus a fixed per-call floor"
          <| fun _ ->
              // The case above with the commonest delta a live table makes in place of the edit: ONE
              // ROW APPENDED, the way `ColumnOps.AppendRows` appends it (every column's list is the
              // prior list with the row on its end). Same nodes, sizes, instrument and condition.
              //
              // Before Phase 359 an append was not in place, so the diff keyed every row of the new
              // table and the seam re-keyed it and re-walked every step's bookkeeping: a one-`Project`
              // pipeline's append tick cost 8 to 18 of its own evaluations (Phase 333's results file).
              // Now the diff reads each column's prefix once, by reference, and keys the appended row
              // alone, and the refresh evaluates it alone; the figures are in
              // docs/incremental-evaluation.md, "An append costs the appended rows". A declined shape is
              // judged as in the case above (Phase 459, `judgeCorpusCell`).
              let failures = System.Collections.Generic.List<string * string>()

              for nd in corpusNodes do
                  for n in [ small; large; 100_000 ] do
                      let w = RowIdentity.byColumn nd.IdCol
                      let before = nd.Mk n
                      let after = appendTo nd 1 before
                      let p = nd.Pipe n
                      let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)

                      let tick () =
                          let a = { after with Columns = after.Columns }
                          let d = ok (Delta.diff w before a)
                          ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d a)

                      Expect.equal
                          (Ok(Incremental.result (tick ())))
                          (DataFrame.evalPipelineInEnv nd.Env p after)
                          (sprintf "%s @ %d: the append tick answers what the reference answers" nd.Name n)

                      let verdict =
                          judgeCorpusCell "append" nd n w before after p (fun () -> tick () |> ignore)

                      Calibration.checkpoint ()

                      verdict
                      |> Option.iter (fun why -> failures.Add((sprintf "append %s @ %d" nd.Name n, why)))

              if failures.Count > 0 then
                  raise (ClockCellsRed(List.ofSeq failures))

          // ================= Phase 448 — the refresh against the evaluation it replaces =================

          clockCase
              "a refresh costs no more than the full evaluation it replaces on every corpus shape the seam accepts, plus a fixed per-call floor"
          <| fun _ ->
              // The two cases above hold the TICK, the diff and the refresh together, against a bound
              // that admits up to 1.6 times the full evaluation or 1.5 times the cell's pre-423 tick.
              // This one holds the claim the seam exists for: the REFRESH alone, handed the delta the
              // diff built, costs no more than evaluating the same source from scratch, plus the
              // per-call floor (`tickFloorMs`). Every corpus node, the one-row edit and the one-row
              // append, at every size `refreshSizes` names, the full evaluation at one thread as above.
              //
              // Phase 439 found three shapes on which the refresh alone cost 2.1 to 3.4 times the full
              // evaluation (`lines`, `window CumulSum`, `group-by high-card`): the refresh assembled its
              // result through cells while the full evaluation had become a few passes over typed
              // vectors. Phase 448 made each assemble its result from the prior one (DECISIONS.md D27;
              // the figures are in docs/incremental-evaluation.md, "A refresh assembles its result from
              // the prior one"). A shape the seam DECLINES (`refreshDeclinedShapes`) refreshes by the
              // full evaluation, so it is named and printed here and not timed against itself; the main
              // suite pins which shapes those are.
              let failures = System.Collections.Generic.List<string * string>()
              let floorMs = tickFloorMs ()

              for nd in corpusNodes do
                  if List.contains nd.Name refreshDeclinedShapes then
                      printfn
                          "  [refresh] %-26s declined by the seam: %s"
                          nd.Name
                          (match (Incremental.plan (nd.Pipe small)).Strategy with
                           | ReferenceOnly why -> Incremental.reasonString why
                           | _ -> "NOT DECLINED - the main suite's pin is red")
                  else
                      for kind in [ "edit"; "append" ] do
                          for n in refreshSizes do
                              let w = RowIdentity.byColumn nd.IdCol
                              let before = nd.Mk n
                              let big = if kind = "edit" then before else nd.Mk(n + 1)

                              let edited () =
                                  if kind = "edit" then
                                      setCell nd.EditCol (n / 2) nd.EditTo before
                                  else
                                      appendFrom big nd 1 before

                              let p = nd.Pipe n
                              let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)

                              // Phase 451 — each call refreshes a source of its own, drawn in turn from
                              // a pool of prepared (source, delta) pairs (`refreshPool`), as a consumer's
                              // tick does: one source refreshed over and over measured the collector's
                              // heap budget, not the refresh (DECISIONS.md D42).
                              let pool =
                                  Array.init (refreshPool n) (fun _ ->
                                      let after = edited ()
                                      after, ok (Delta.diff w before after))

                              let after, d = pool[0]

                              let refreshOf (after: Table, d: TableDelta) =
                                  ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d after)

                              Expect.equal
                                  (Ok(Incremental.result (refreshOf pool[0])))
                                  (DataFrame.evalPipelineInEnv nd.Env p after)
                                  (sprintf "%s %s @ %d: the refresh answers what the reference answers" kind nd.Name n)

                              let mutable next = 0
                              let gen2Before = System.GC.CollectionCount 2

                              // Phase 605 — the refresh and the full evaluation in interleaved pairs
                              // (`pairedReading`), judged by the median of the per-round ratios.
                              let reading =
                                  pairedReading
                                      (fun () ->
                                          refreshOf pool[next] |> ignore
                                          next <- (next + 1) % pool.Length)
                                      (fun () -> fullAtOneThread nd.Env p after |> ok |> ignore)

                              let fullMs = reading.GBestMs
                              let refreshMs = reading.Ratio * fullMs

                              // The generation-2 collections the measurement drew, less the ones
                              // `pairedReading` forces before each sample: the figure that moved with the
                              // heap budget before Phase 451, printed so a reading that moves with it
                              // again is visible in the log.
                              let gen2 = System.GC.CollectionCount 2 - gen2Before - pairedForcedCollections

                              printfn
                                  "  [refresh] %-26s %-6s @ %6d: refresh %8.3f ms vs full %8.3f ms (x%.2f pair median, best refresh %.3f ms; allowed x1.0 full + floor %.3f ms; %d gen-2)"
                                  nd.Name
                                  kind
                                  n
                                  refreshMs
                                  fullMs
                                  reading.Ratio
                                  reading.FBestMs
                                  floorMs
                                  gen2

                              Calibration.checkpoint ()

                              if refreshMs > fullMs + floorMs then
                                  failures.Add(
                                      (sprintf "refresh %s %s @ %d" kind nd.Name n,
                                       sprintf
                                           "%s %s @ %d: the refresh cost %.3f ms against the full evaluation's %.3f ms + %.3f ms floor"
                                           kind
                                           nd.Name
                                           n
                                           refreshMs
                                           fullMs
                                           floorMs)
                                  )

              if failures.Count > 0 then
                  raise (ClockCellsRed(List.ofSeq failures)) ]

/// `byColumn "id"`, counting every key it mints — the witness Phase 273 counted with.
let private countingId (minted: int ref) : RowIdentity<Cell> =
    { idw with
        KeyString =
            fun c ->
                minted.Value <- minted.Value + 1
                idw.KeyString c }

/// Phase 605 — `w` counting every row it is asked to key and every key it renders: the witness a
/// declined tick's refresh is counted with. A scheme of its own, so no key minted under `w`'s is read
/// back for it.
let private countingKeys (asked: int ref) (w: RowIdentity<'Id>) : RowIdentity<'Id> =
    { Scheme = w.Scheme + "+counted"
      KeyOf =
        fun t ->
            let keyAt = w.KeyOf t

            fun i ->
                asked.Value <- asked.Value + 1
                keyAt i
      KeyString =
        fun k ->
            asked.Value <- asked.Value + 1
            w.KeyString k }

/// Phase 605 — what a declined tick may allocate, as a multiple of one diff and one reference
/// evaluation of the same source. Measured (docs/incremental-evaluation.md, "The clock leg reads red
/// only for a regression"): the shipped tick reads x1.00 to x1.01, a second reference evaluation x1.6
/// and above.
let private declinedTickAllocBound = 1.25

/// The keying floor of a diff by identity: every row's key, minted once through the witness.
let private keying (w: RowIdentity<Cell>) (t: Table) : string[] =
    let keyAt = w.KeyOf t
    let n = Table.rowCount t
    let keys: string[] = Array.zeroCreate n

    for i in 0 .. n - 1 do
        match keyAt i with
        | Some k -> keys[i] <- w.KeyString k
        | None -> ()

    keys

// The main suite's half of the family: the claims a COUNT can state. Phase 282 moved every case
// whose claim is about time to `clockTests` above; what stays here asserts work, exactly, and prints
// the clock figure beside it so the gate log still carries the numbers.
[<Tests>]
let scalingTests =
    testList
        "Scaling"
        [ testCase "the clock leg holds exactly the inventory's CLOCK cases"
          <| fun _ ->
              // The leg's own run count is checked against `clockInventory` by the entry point; this
              // pins the inventory against the list, so neither can move without the other.
              Expect.equal
                  (Test.toTestCodeList clockTests |> Seq.length)
                  clockInventory
                  "the clock leg's case count is the inventory's — update both, and the doc's table"

          testCase "a clock case is red only when the same cell is red on every counted attempt"
          <| fun _ ->
              // Phase 449 (operator ruling 2026-10-13, the sixth; DECISIONS.md D22). The rule is pure,
              // so it is pinned here, where no clock runs; the leg applies it to the cells it judges.
              let attempts (cells: string list list) = cells |> List.map Set.ofList

              Expect.equal
                  (clockCellVerdict (
                      attempts
                          [ [ "edit lines @ 20000" ]
                            [ "edit window CumulSum @ 20000" ]
                            [ "append byRegion @ 100000" ] ]
                  ))
                  (Some ClockGreen)
                  "a different cell red on each attempt is green"

              Expect.equal
                  (clockCellVerdict (
                      attempts
                          [ [ "edit lines @ 20000"; "append byRegion @ 100000" ]
                            [ "edit lines @ 20000" ]
                            [ "edit window CumulSum @ 20000"; "edit lines @ 20000" ] ]
                  ))
                  (Some ClockRed)
                  "one cell red on all three attempts is red, whatever else is red beside it"

              Expect.equal
                  (clockCellVerdict (attempts [ [ "a" ]; [ "a" ] ]))
                  None
                  "two red attempts in one cell are not yet a verdict"

              Expect.equal
                  (clockCellVerdict (attempts [ [ "a" ]; [ "b" ] ]))
                  (Some ClockGreen)
                  "the case is green as soon as no cell is red on every attempt so far"

              Expect.equal (clockCellVerdict (attempts [ [] ])) (Some ClockGreen) "a green attempt is green"

          testCase "the shapes the seam declines are exactly the named ones"
          <| fun _ ->
              // Phase 448 (DECISIONS.md D27): the refresh-against-full clock case names the declined
              // shapes and holds every other one, so which shapes the seam declines is pinned here,
              // against the plan itself, where no clock runs.
              let declined =
                  corpusNodes
                  |> List.filter (fun nd -> not (Incremental.isIncremental (Incremental.plan (nd.Pipe small))))
                  |> List.map _.Name

              Expect.equal
                  declined
                  refreshDeclinedShapes
                  "the corpus shapes the seam declines are the named ones; a shape that comes to be declined, or stops being, moves this list and DECISIONS"

              // A declined shape's refresh is the full evaluation, VISIBLY: its footprint says so,
              // with the plan's reason.
              for nd in corpusNodes do
                  if List.contains nd.Name refreshDeclinedShapes then
                      let w = RowIdentity.byColumn nd.IdCol
                      let before = nd.Mk small
                      let after = setCell nd.EditCol (small / 2) nd.EditTo before
                      let p = nd.Pipe small
                      let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)
                      let d = ok (Delta.diff w before after)

                      let refreshed =
                          ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d after)

                      match (Incremental.footprint refreshed).Recompute, (Incremental.plan p).Strategy with
                      | FullRecompute(_, why), ReferenceOnly planned ->
                          Expect.equal why planned (sprintf "%s: the refresh names the plan's reason" nd.Name)
                      | other, _ ->
                          failtestf "%s: a declined shape's refresh must report a full evaluation, got %A" nd.Name other

          testCase
              "a declined tick does the work its decline names, and no more: one diff, one reference evaluation, no refresh"
          <| fun _ ->
              // Phase 605 — the claim the declined cells of the two corpus tick cases made on the clock,
              // as COUNTS (Phase 282's rule: a count where a count exists). A declined tick IS a diff
              // and a reference evaluation, so timing it against a diff and a reference evaluation
              // compared two timings of one piece of work, and at 100,000 rows the per-call floor was
              // under 1% of them, below their spread: three Compute landings went red or reached no
              // verdict on unchanged trees that way. What the tick DOES is stated here: the seam
              // declined it for the plan's own reason, its refresh keyed no row and evaluated the
              // pipeline once, and the tick allocated what one diff and one reference evaluation
              // allocate, within `declinedTickAllocBound`. A second reference evaluation is red here
              // (shown with a temporary patch, docs/incremental-evaluation.md, "The clock leg reads
              // red only for a regression"); the clock leg keeps the figures, and the one overhead a
              // count cannot see (`declinedOverheadBound`).
              let fresh (t: Table) : Table = { t with Columns = t.Columns }

              for nd in corpusNodes do
                  if List.contains nd.Name refreshDeclinedShapes then
                      for kind in [ "edit"; "append" ] do
                          let asked = ref 0
                          let w = countingKeys asked (RowIdentity.byColumn nd.IdCol)
                          let before = nd.Mk small

                          let after =
                              if kind = "edit" then
                                  setCell nd.EditCol (small / 2) nd.EditTo before
                              else
                                  appendTo nd 1 before

                          let p = nd.Pipe small
                          let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)
                          let cell = sprintf "%s %s @ %d" kind nd.Name small

                          let tick (a: Table) =
                              let d = ok (Delta.diff w before a)
                              ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d a)

                          let reference (a: Table) =
                              DataFrame.evalPreparedCounted DataFrame.noResolve nd.Env p (DataFrame.prepare a)
                              |> ok

                          // The work, counted: what the refresh keyed, and what its footprint says it
                          // evaluated, against what ONE reference evaluation of the same source evaluates.
                          let a = fresh after
                          let d = ok (Delta.diff w before a)
                          asked.Value <- 0
                          let refreshed = ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d a)
                          let refreshKeyed = asked.Value
                          let output, evaluatedOnce = reference (fresh after)

                          Expect.equal
                              (Incremental.result refreshed)
                              output
                              (sprintf "%s: the tick answers what the reference answers" cell)

                          match (Incremental.footprint refreshed).Recompute, (Incremental.plan p).Strategy with
                          | FullRecompute(evaluated, why), ReferenceOnly planned ->
                              Expect.equal why planned (sprintf "%s: declined for the plan's own reason" cell)

                              Expect.equal
                                  evaluated
                                  evaluatedOnce
                                  (sprintf
                                      "%s: the refresh evaluated the pipeline once, as one reference evaluation does"
                                      cell)
                          | other, _ -> failtestf "%s: a declined tick must report a full evaluation, got %A" cell other

                          Expect.equal
                              refreshKeyed
                              0
                              (sprintf "%s: a declined refresh keys no row - it attempted no restricted refresh" cell)

                          // The work, by its allocation: the tick against one diff and one reference
                          // evaluation, each over a fresh source object as the tick's is.
                          let tickBytes = allocatedBytes (fun () -> tick (fresh after) |> ignore)

                          let diffBytes =
                              allocatedBytes (fun () -> Delta.diff w before (fresh after) |> ok |> ignore)

                          let referenceBytes = allocatedBytes (fun () -> reference (fresh after) |> ignore)
                          let allocRatio = float tickBytes / float (diffBytes + referenceBytes)

                          printfn
                              "  [declined] %-26s %-6s @ %6d: %s; refresh keyed %d rows, evaluated %d; tick %d B vs diff %d B + reference %d B (x%.3f, bound x%.2f)"
                              nd.Name
                              kind
                              small
                              (match (Incremental.plan p).Strategy with
                               | ReferenceOnly why -> Incremental.reasonString why
                               | _ -> "NOT DECLINED")
                              refreshKeyed
                              evaluatedOnce
                              tickBytes
                              diffBytes
                              referenceBytes
                              allocRatio
                              declinedTickAllocBound

                          Expect.isLessThanOrEqual
                              allocRatio
                              declinedTickAllocBound
                              (sprintf
                                  "%s: a declined tick allocates one diff and one reference evaluation and a little more, not a second evaluation"
                                  cell)

          testCase "the clock leg's saturation rule: above k times the baseline, or a bracket disagreeing by k"
          <| fun _ ->
              // Phase 285. The rule is pure, so it is pinned here, in the main suite, where no clock
              // runs; the leg applies it to readings it times.
              let k = Calibration.k
              let b = 10.0
              Expect.isFalse (Calibration.saturated b [ b; b ]) "a window reading the baseline is not saturated"

              Expect.isFalse
                  (Calibration.saturated b [ b; 1.2 * b; 1.2 * b; b ])
                  "a steady window within k of the baseline is not saturated"

              Expect.isTrue
                  (Calibration.saturated b [ b; (k + 0.01) * b ])
                  "a reading above k times the baseline is saturated"

              Expect.isTrue
                  (Calibration.saturated b [ 0.7 * b; 0.7 * (k + 0.01) * b ])
                  "two consecutive readings disagreeing by more than k are saturated, below k times the baseline"

              // Consecutive, not highest-against-lowest: a slow drift across a long window's cells
              // touches no one cell's bracket.
              Expect.isFalse
                  (Calibration.saturated b [ 0.7 * b; 0.8 * b; 0.9 * b; b ])
                  "a drift whose every step is within k is not saturated"

          testCase "the top-N step itself is a single pass, and the obvious shape is not"
          <| fun _ ->
              // The go-red half of the claim below, and the reason it is a finding rather than an
              // assertion of the status quo: BOTH shapes are measured on the same instrument over
              // the same two sizes, and the naive one is required to FAIL the bound the shipped one
              // passes. Without that, "the maintenance is linear" is a sentence no run can refute.
              //
              // The instrument is a COUNT of element visits, exact and clock-free — see the note on
              // the two models above for the two confounds that made the timed form report the
              // naive shape as passing.
              let visits (f: int ref -> int list -> int list) (n: int) =
                  let c = ref 0
                  f c [ 0 .. n - 1 ] |> ignore
                  float c.Value

              let ratioOf f = visits f large / visits f small

              let shipped = ratioOf (fun c -> keepPositional c 0 10)
              let naive = ratioOf (fun c -> keepByIndexLookup c 0 10)

              printfn
                  "  [scaling] %-28s positional %6.2f   index-lookup %8.2f   (bound %.0f, linear %.0f)"
                  "limit step (visits)"
                  shipped
                  naive
                  ratioBound
                  sizeRatio

              // The answers agree — a cost comparison between two functions that compute different
              // things is not a finding about cost.
              Expect.equal
                  (keepPositional (ref 0) 0 10 [ 0 .. large - 1 ])
                  (keepByIndexLookup (ref 0) 0 10 [ 0 .. large - 1 ])
                  "both shapes keep the same rows"

              Expect.equal
                  (visits (fun c -> keepPositional c 0 10) large)
                  (float large)
                  "the shipped shape visits each element exactly once — one pass, by count and not by inspection"

              Expect.isGreaterThan
                  naive
                  ratioBound
                  "the index-lookup shape is QUADRATIC — if this ever passes the bound, the bound has stopped discriminating and the case below proves nothing"

              Expect.equal
                  shipped
                  sizeRatio
                  "and the shipped shape is EXACTLY linear: twenty times the rows, twenty times the visits"

          testCase "Delta.diff costs what keying the two tables costs, at either size"
          <| fun _ ->
              // A table-fed caller (the everyday one: a fresh `Table` per tick) pays `Delta.diff`
              // against the prior source and THEN the refresh, so the diff is half of what the seam
              // costs it. Until Phase 272 that half was the larger one by far: see `diffFloorAllocBound`.
              //
              // The instrument is the diff's own FLOOR rather than the evaluator, on purpose. A diff
              // by identity must ask the witness for every row's key in both tables — `KeyString` is
              // the only thing that can say what a key is — so minting those strings is work no
              // implementation of this signature avoids. Held against that, the bound says "the diff
              // costs the keying plus a constant", which is a statement about the diff alone: it does
              // not move when the evaluator gets faster, so it is not a threshold a later phase has
              // to loosen for someone else's improvement.
              //
              // Phase 282 — COUNTED, where Phases 272 and 273 timed it. Two counts, one per way the
              // claim can break: the keys the diff mints (exactly one per row per table — a diff
              // that mints a key twice is Phase 273's regression) and the bytes it allocates against
              // the bytes the keying allocates (a token string per cell is Phase 272's). The clock
              // figures are printed beside them, unasserted.
              //
              // Phase 273 — every call diffs FRESH table objects. `Delta.diff` remembers the keys it
              // minted for a table and reads them back when it meets that very object again, so
              // re-diffing the same two tables would measure a diff that mints nothing and hold it
              // against a floor it no longer pays. A fresh record over the same columns is what a
              // caller that has never keyed either table hands in.
              let fresh (t: Table) : Table = { t with Columns = t.Columns }

              for n in [ large; small ] do
                  let before = build n
                  let after = editOne before

                  let minted = ref 0

                  Delta.diff (countingId minted) (fresh before) (fresh after) |> ok |> ignore

                  let diffBytes =
                      allocatedBytes (fun () -> Delta.diff idw (fresh before) (fresh after) |> ok |> ignore)

                  let floorBytes =
                      allocatedBytes (fun () ->
                          keying idw before |> ignore
                          keying idw after |> ignore)

                  let diffMs =
                      bestMs 5 (fun () -> Delta.diff idw (fresh before) (fresh after) |> ok |> ignore)

                  let floorMs =
                      bestMs 5 (fun () ->
                          keying idw before |> ignore
                          keying idw after |> ignore)

                  let allocRatio = float diffBytes / float floorBytes

                  printfn
                      "  [scaling] %-28s keys %d for %d rows; diff %d B vs keying %d B (x%.2f); clock diff %.2f ms vs keying %.2f ms (x%.2f) @ %d"
                      "Delta.diff against its floor"
                      minted.Value
                      (2 * n)
                      diffBytes
                      floorBytes
                      allocRatio
                      diffMs
                      floorMs
                      (diffMs / floorMs)
                      n

                  Expect.equal
                      minted.Value
                      (2 * n)
                      "the diff mints each row's key once per table — a second minting is the work Phase 273 removed"

                  Expect.isLessThan
                      allocRatio
                      diffFloorAllocBound
                      "the diff must allocate the keying of both tables and a constant factor more, not a token string per cell" ]

// ---------------------------------------------------------------------------
//  Phase 359 — an append-only tick costs the appended rows.
// ---------------------------------------------------------------------------

/// The keyed diff's answer for `w`: the same witness with neither of its declarations (a copy is a
/// new record, so it carries no `KeyColumns` and no key equality), which takes neither the append
/// path nor the typed pairing — the reference every faster path is held to.
let private keyedOnly (w: RowIdentity<'Id>) : RowIdentity<'Id> = { w with Scheme = w.Scheme }

/// The appends a law draws: one row, a few, and as many as the table holds.
let private appendSizes (n: int) = [ 1; 7; n ]

[<Tests>]
let appendTests =
    testList
        "Append (Phase 359)"
        [ testCase "an append tick keys the appended rows alone: the diff mints the tail's keys, the refresh none"
          <| fun _ ->
              let minted = ref 0
              // `countingId` is a COPY of `idw`, so it declares nothing; declare its key column, as
              // `byColumn` does, so the diff may take the append path for it.
              let w = KeyColumns.declare [ "id" ] (countingId minted)
              let node = corpusNodes |> List.find (fun nd -> nd.Name = "filter > groupBy")

              for n in [ 1_000; 20_000 ] do
                  let before = build n
                  let mutable prior = before
                  let mutable s = ok (Incremental.primeOn w pipeline before)

                  for k in [ 1; 9; 1 ] do
                      let after = appendTo node k prior
                      minted.Value <- 0
                      let d = ok (Delta.diff w prior after)

                      Expect.equal minted.Value k (sprintf "the diff mints the %d appended keys alone @ %d" k n)

                      Expect.equal
                          d
                          (ok (Delta.diff (keyedOnly w) prior after))
                          "the append diff answers what the keyed diff answers"

                      minted.Value <- 0
                      s <- ok (Incremental.refreshOn w pipeline s d after)

                      Expect.equal minted.Value 0 "the refresh mints no key: the delta carried every one"

                      Expect.equal
                          (Ok(Incremental.result s))
                          (DataFrame.evalPipeline pipeline after)
                          "the refresh answers what the reference answers"

                      match (Incremental.footprint s).Recompute with
                      | GroupsRecomputed(rows, _) -> Expect.equal rows k "the refresh evaluates the appended rows alone"
                      | other -> failtestf "expected a restricted refresh, got %A" other

                      prior <- after

          // Phase 451 — the representation pin behind the 20,000-row refresh-against-full cell. An
          // in-place append grew the row tokens, a step's cells and the rows' groups by
          // re-allocating each whole, and at 20,000 rows each such array is a large object (85,000
          // bytes or more), collected only with generation 2 (DECISIONS.md D42). Over every corpus
          // node the seam accepts, a prime and two chained appends: every array any of the three
          // states holds per row is below the threshold, and each append SHARES every chunk of the
          // prior state's caches it does not write — the last chunk, which it extends, aside. A flat
          // re-allocation fails both.
          testCase "an append re-allocates no per-row cache on the large-object heap, and shares the prior chunks"
          <| fun _ ->
              let threshold = 85_000
              let n = 20_000

              let bytes (a: System.Array) =
                  a.Length
                  * (if a.GetType().GetElementType() = typeof<int> then
                         4
                     else
                         System.IntPtr.Size)

              for nd in corpusNodes do
                  if not (List.contains nd.Name refreshDeclinedShapes) then
                      let w = RowIdentity.byColumn nd.IdCol
                      let p = nd.Pipe n
                      let t0 = nd.Mk n
                      let t1 = appendTo nd 1 t0
                      let t2 = appendTo nd 1 t1
                      let s0 = ok (Incremental.prime DataFrame.noResolve nd.Env w p t0)

                      let s1 =
                          ok (Incremental.refresh DataFrame.noResolve nd.Env w p s0 (ok (Delta.diff w t0 t1)) t1)

                      let s2 =
                          ok (Incremental.refresh DataFrame.noResolve nd.Env w p s1 (ok (Delta.diff w t1 t2)) t2)

                      Expect.equal
                          (Ok(Incremental.result s2))
                          (DataFrame.evalPipelineInEnv nd.Env p t2)
                          (sprintf "%s: the chained refresh answers what the reference answers" nd.Name)

                      for s, label in [ s0, "prime"; s1, "first append"; s2, "second append" ] do
                          for name, arrays in Incremental.rowCaches s do
                              for a in arrays do
                                  Expect.isLessThan
                                      (bytes a)
                                      threshold
                                      (sprintf
                                          "%s, the %s: the %s cache holds an array of %d entries, a large object"
                                          nd.Name
                                          label
                                          name
                                          a.Length)

                      for older, newer, label in [ s0, s1, "first"; s1, s2, "second" ] do
                          let before = Map.ofList (Incremental.rowCaches older)

                          for name, arrays in Incremental.rowCaches newer do
                              match Map.tryFind name before with
                              | Some prior when prior.Length > 0 ->
                                  for k in 0 .. prior.Length - 2 do
                                      Expect.isTrue
                                          (obj.ReferenceEquals(arrays[k], prior[k]))
                                          (sprintf
                                              "%s: the %s append re-allocated chunk %d of the %s cache, which it does not write"
                                              nd.Name
                                              label
                                              k
                                              name)
                              | _ -> ()

          testCase "append ticks of 1, k and n rows over every corpus pipeline answer the full evaluation, chained"
          <| fun _ ->
              for nd in corpusNodes do
                  for n in [ 40; 300 ] do
                      for k in appendSizes n do
                          let w = RowIdentity.byColumn nd.IdCol
                          let p = nd.Pipe n
                          let t0 = nd.Mk n
                          let mutable prior = t0
                          let mutable state = ok (Incremental.prime DataFrame.noResolve nd.Env w p t0)

                          // Three ticks in a row: each refresh starts from the state the last one left.
                          for tick in 1..3 do
                              let after = appendTo nd k prior
                              let d = ok (Delta.diff w prior after)

                              Expect.equal
                                  d
                                  (ok (Delta.diff (keyedOnly w) prior after))
                                  (sprintf "%s @ %d +%d tick %d: the append diff is the keyed diff" nd.Name n k tick)

                              state <- ok (Incremental.refresh DataFrame.noResolve nd.Env w p state d after)

                              Expect.equal
                                  (Ok(Incremental.result state))
                                  (DataFrame.evalPipelineInEnv nd.Env p after)
                                  (sprintf "%s @ %d +%d tick %d: refresh equals full" nd.Name n k tick)

                              prior <- after

          testCase
              "an append beside an edit or a key change answers the full evaluation, and is red against a perturbed prefix check"
          <| fun _ ->
              let mutable redDeltas = 0
              let mutable redRefreshes = 0
              let mutable visible = 0

              for nd in corpusNodes do
                  for seed in 0..5 do
                      let rng = System.Random(seed * 7919 + nd.Name.Length)
                      let n = 30 + rng.Next 60
                      let w = RowIdentity.byColumn nd.IdCol
                      let p = nd.Pipe n
                      let before = nd.Mk n
                      let state = ok (Incremental.prime DataFrame.noResolve nd.Env w p before)
                      let row = rng.Next n
                      let appended = appendTo nd (1 + rng.Next 5) before

                      // An edit of one prefix row beside the append, and a prefix row whose KEY moved.
                      let edited = setCell nd.EditCol row nd.EditTo appended

                      let rekeyed =
                          let moved =
                              match List.head (Column.toCells (Table.tryColumn nd.IdCol before).Value) with
                              | Int _ -> Int(-1 - row)
                              | _ -> Str("moved" + string row)

                          setCell nd.IdCol row moved appended

                      for label, after in [ "edit", edited; "key change", rekeyed ] do
                          let d = ok (Delta.diff w before after)

                          Expect.equal
                              d
                              (ok (Delta.diff (keyedOnly w) before after))
                              (sprintf "%s seed %d, %s: the diff is the keyed diff" nd.Name seed label)

                          let full = DataFrame.evalPipelineInEnv nd.Env p after

                          Expect.equal
                              (Incremental.refresh DataFrame.noResolve nd.Env w p state d after
                               |> Result.map Incremental.result)
                              full
                              (sprintf "%s seed %d, %s: refresh equals full" nd.Name seed label)

                          // The perturbation takes the prefix as unchanged without reading a cell of it.
                          // Over a fresh table object: `after` is keyed now, and a keyed `after` takes
                          // the keyed diff whichever path was asked for.
                          let after = { after with Columns = after.Columns }
                          let perturbed = ok (Delta.diffTrustingPrefix w before after)

                          if perturbed <> d then
                              redDeltas <- redDeltas + 1

                          // Where an EDIT reaches the answer, and the pipeline is not declined (a
                          // declined refresh re-evaluates whatever the delta says), the refresh fed the
                          // perturbed delta must answer wrongly: it reuses what it computed from the old
                          // cell. (A key change can reach the answer only through the key column's own
                          // list, which a refresh hands back as it is, so it is held at the delta.)
                          if
                              label = "edit"
                              && full <> DataFrame.evalPipelineInEnv nd.Env p appended
                              && Incremental.isIncremental (Incremental.plan p)
                          then
                              visible <- visible + 1

                              let answered =
                                  Incremental.refresh DataFrame.noResolve nd.Env w p state perturbed after
                                  |> Result.map Incremental.result

                              if answered <> full then
                                  redRefreshes <- redRefreshes + 1

              // Every key change, and every edit but one that writes the value the cell already held,
              // is a change the perturbed delta misses.
              Expect.isGreaterThan redDeltas 100 "the perturbed prefix check gives a wrong delta"
              Expect.isGreaterThan visible 20 "the drawn edits reach the answer of an admitted pipeline"

              Expect.equal
                  redRefreshes
                  visible
                  "a refresh fed the perturbed delta answers wrongly wherever the change reaches the answer"

          testCase
              "the append diff over drawn tables: the keyed diff's delta, refusal and payload, for one key column and two"
          <| fun _ ->
              let pool =
                  [| Null
                     Int 1
                     Int 2
                     Float 0.0
                     Float -0.0
                     Float nan
                     Decimal "1.50"
                     Decimal "1.5" |]

              let mutable appendsTaken = 0

              for seed in 0..1499 do
                  let rng = System.Random(seed)
                  let n = rng.Next 10
                  let k = 1 + rng.Next 4
                  let idOf i = Str(sprintf "k%d" i)
                  let ids = [ for i in 0 .. n - 1 -> idOf i ]
                  let k2 = [ for i in 0 .. n - 1 -> Int(i % 3) ]
                  let vs = [ for _ in 1..n -> pool[rng.Next pool.Length] ]

                  // The tail's keys: fresh, or now and then repeating a prefix key or an earlier tail
                  // key, or missing — the keyed diff's refusals.
                  let tailIds =
                      [ for j in 0 .. k - 1 ->
                            match rng.Next 16 with
                            | 0 when n > 0 -> idOf (rng.Next n)
                            | 1 when j > 0 -> idOf (n + rng.Next j)
                            | 2 -> Null
                            | _ -> idOf (n + j) ]

                  // The prefix's other cells: unchanged, or (one draw in three) one of them redrawn,
                  // from a pool where 0.0 / -0.0 and 1.50 / 1.5 are distinct contents.
                  let vs' =
                      if n > 0 && rng.Next 3 = 0 then
                          let i = rng.Next n
                          vs |> List.mapi (fun j v -> if j = i then pool[rng.Next pool.Length] else v)
                      else
                          vs

                  let mk (idCells: Cell list) (k2Cells: Cell list) (v: Cell list) : Table =
                      { Schema =
                          [ Field.create "id" StringType
                            Field.create "k2" IntType
                            Field.create "v" FloatType ]
                        Columns =
                          [ KitColumn.create "id" StringType idCells
                            KitColumn.create "k2" IntType k2Cells
                            KitColumn.create "v" FloatType v ] }

                  let before = mk ids k2 vs

                  let after =
                      mk
                          (ids @ tailIds)
                          (k2 @ [ for j in 0 .. k - 1 -> Int((n + j) % 3) ])
                          (vs' @ [ for _ in 1..k -> pool[rng.Next pool.Length] ])

                  let check (label: string) (w: RowIdentity<'Id>) =
                      // The before side keyed first, as a tick's is (the previous tick's `after`, or the
                      // source the state evaluated): the append path requires it.
                      Delta.diff w before before |> ok |> ignore
                      let fast = Delta.diff w before after
                      let keyed = Delta.diff (keyedOnly w) before after

                      Expect.equal fast keyed (sprintf "%s, seed %d: the keyed diff's answer" label seed)

                      match fast with
                      | Ok d when (KeyedIndexes.appendOf d after).IsSome -> appendsTaken <- appendsTaken + 1
                      | _ -> ()

                  check "one key column" (RowIdentity.byColumn "id")
                  check "two key columns" (RowIdentity.byColumns [ "id"; "k2" ])

              Expect.isGreaterThan appendsTaken 1000 "the draws reach the append path, not only its refusals"

          testCase
              "a long run of appends, a branch at every tick, and refused ticks: each answer the keyed diff's, at every depth of the key chain"
          <| fun _ ->
              let w = RowIdentity.byColumn "id"
              let rng = System.Random 359

              let mk (ids: Cell list) : Table =
                  { Schema = [ Field.create "id" IntType ]
                    Columns = [ KitColumn.create "id" IntType ids ] }

              let mutable before = mk [ for i in 0..49 -> Int i ]
              let mutable next = 50
              let mutable refused = 0
              let mutable taken = 0

              Delta.diff w before before |> ok |> ignore

              for tick in 1..200 do
                  let k = 1 + rng.Next(if tick % 50 = 0 then 300 else 4)
                  let ids = Column.toCells (Table.tryColumn "id" before).Value
                  let fresh = [ for j in 0 .. k - 1 -> Int(next + j) ]

                  // One tick in seven repeats a key the table already holds, from any depth of it.
                  let tail =
                      if tick % 7 = 0 then
                          fresh @ [ Int(rng.Next next) ]
                      else
                          fresh

                  let after = mk (ids @ tail)
                  let fast = Delta.diff w before after
                  Expect.equal fast (Delta.diff (keyedOnly w) before after) (sprintf "tick %d" tick)

                  // A branch: a second append to the same table, answered independently of the first.
                  let branch = mk (ids @ [ Int(next + 1_000_000) ])

                  Expect.equal
                      (Delta.diff w before branch)
                      (Delta.diff (keyedOnly w) before branch)
                      (sprintf "tick %d, the branch" tick)

                  match fast with
                  | Ok d ->
                      if (KeyedIndexes.appendOf d after).IsSome then
                          taken <- taken + 1

                      before <- after
                      next <- next + k
                  | Error _ -> refused <- refused + 1

              Expect.isGreaterThan refused 20 "the run reaches the duplicate refusal at many depths"
              Expect.isGreaterThan taken 150 "and takes the append path on every other tick" ]
