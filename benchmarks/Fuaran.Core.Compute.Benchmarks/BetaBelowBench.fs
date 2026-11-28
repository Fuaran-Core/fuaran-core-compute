/// Phase 655 — the measurement behind decision D655.1: the incomplete beta function, its complement
/// and both inverses below a parameter sum of `128`, sampled so that every corner is drawn, on this
/// host.
///
/// The harness prints nanoseconds per value over a pinned seeded sample (the same draw on every
/// host: Park and Miller's generator and the pinned `exp` and `ln`), then the sample itself with the
/// package's answers as IEEE-754 bit patterns between `BEGIN beta-below-samples` and `END` lines, one
/// `<op>:<a's band>,<b's band>@<placement> <operands> <answer>` a line. Those lines are what
/// `tests/Fuaran.Core.Compute.Tests/SpecialReference/special_reference.py check` reads to state each
/// function's error against the fifty-digit reference by range, and two hosts' lines are compared
/// byte for byte.
///
/// A parameter's band is `tiny` (`[1e-6, 0.05)`), `small` (`[0.05, 1)`), `mid` (`[1, 10)`) or `large`
/// (`[10, 128)`), drawn log-uniformly, the pair redrawn until it sums below `128`; `edge` draws each
/// parameter from the values the function changes form at (one and ten, and the doubles beside them)
/// and a few beside. The argument's placement is `mean` (within six standard deviations of the mean),
/// `uniform`, `near-zero` (`x` log-uniform down to `1e-300`, or to where `xᵃ` is `1e-280`),
/// `near-one` (`1 − x` log-uniform down to `1e-15.9`, or to where `(1 − x)ᵇ` is `1e-280`), `switch`
/// (within a twentieth of `(a + 1) / (a + b + 2)`, where the function passes from one fraction to
/// the mirrored one) and `threshold` (within `0.005` of `0.01` or of `0.99`, where a series took
/// over until this phase). An inverse's probability is `p-uniform`, `p-low` (log-uniform down to
/// `1e-30`) or `p-high` (within `1e-15.9` of one).
/// `node Program.js <runs> beta-below`, or the same program on .NET; `beta-below samples` prints the
/// sample without timing it.
module Fuaran.Core.Compute.Benchmarks.BetaBelowBench

open Fuaran.Compute.Elementary
open Fuaran.Core.Compute.Benchmarks.ElementaryBench
open Fuaran.Core.Compute.Benchmarks.SpecialBench

/// A band of one parameter: its label and how one value of it is drawn.
type private Band = { Label: string; Draw: Draw -> float }

/// The values a parameter changes the function's form at (one and ten), the doubles either side of
/// each, and a few beside.
let private edges: float[] =
    [| 0.5
       1.0 - twoTo -53
       1.0
       1.0 + twoTo -52
       1.5
       2.0
       9.5
       10.0 - twoTo -49
       10.0
       10.0 + twoTo -49
       10.5 |]

let private bands: Band list =
    [ { Label = "tiny"
        Draw = fun d -> logUniform d 1e-6 0.05 }
      { Label = "small"
        Draw = fun d -> logUniform d 0.05 1.0 }
      { Label = "mid"
        Draw = fun d -> logUniform d 1.0 10.0 }
      { Label = "large"
        Draw = fun d -> logUniform d 10.0 128.0 }
      { Label = "edge"
        Draw = fun d -> edges[int (d.Unit() * float edges.Length)] } ]

/// A parameter pair of the two bands that sums below `128`.
let rec private pair (d: Draw) (first: Band) (second: Band) : float * float =
    let a = first.Draw d
    let b = second.Draw d
    if a + b < 128.0 then a, b else pair d first second

/// `10^(−e)` with `e` uniform over `[0.3, deepest)`.
let private decades (d: Draw) (deepest: float) : float =
    Elementary.pow 10.0 (-(d.Range 0.3 deepest))

/// How many decades a variable raised to `power` may fall before the result is below `1e-280`.
let private reach (limit: float) (power: float) : float =
    let r = 280.0 / power
    if r < limit then (if r > 0.6 then r else 0.6) else limit

/// The placements of the argument: a label and the argument for a parameter pair.
let private placements: (string * (Draw -> float -> float -> float)) list =
    [ "mean",
      (fun d a b ->
          let mean = a / (a + b)
          let sd = sqrt (a * b / ((a + b) * (a + b) * (a + b + 1.0)))
          mean + d.Range -6.0 6.0 * sd)
      "uniform", (fun d _ _ -> d.Unit())
      "near-zero", (fun d a _ -> decades d (reach 300.0 a))
      "near-one", (fun d _ b -> 1.0 - decades d (reach 15.9 b))
      "switch", (fun d a b -> (a + 1.0) / (a + b + 2.0) * (1.0 + d.Range -0.05 0.05))
      "threshold", (fun d _ _ -> (if d.Unit() < 0.5 then 0.01 else 0.99) + d.Range -0.005 0.005) ]

/// The placements of an inverse's probability.
let private probabilities: (string * (Draw -> float)) list =
    [ "p-uniform", (fun d -> d.Unit())
      "p-low", (fun d -> decades d 30.0)
      "p-high", (fun d -> 1.0 - decades d 15.9) ]

/// One measured family of lines: the function, the range (`<a's band>,<b's band>@<placement>`), the
/// operands and the function over them.
type private Family =
    { Op: string
      Range: string
      Inputs: float[][]
      Apply: float[] -> float }

/// Inside `(0, 1)`, or the fallback.
let private inside (v: float) (fallback: float) : float =
    if v > 0.0 && v < 1.0 then v else fallback

let run (runs: int) (samplesOnly: bool) : unit =
    let d = Draw 655

    // One draw of triples a range, read by the function and by its complement; one draw of
    // parameter pairs with a probability, read by the two inverses.
    let ranges =
        [ for first in bands do
              for second in bands do
                  for label, place in placements do
                      let points =
                          draws 150 (fun () ->
                              let a, b = pair d first second
                              [| a; b; inside (place d a b) (a / (a + b)) |])

                      yield sprintf "%s,%s@%s" first.Label second.Label label, points ]

    let inverseRanges =
        [ for first in bands do
              for second in bands do
                  for label, place in probabilities do
                      let points =
                          draws 80 (fun () ->
                              let a, b = pair d first second
                              [| a; b; inside (place d) 0.5 |])

                      yield sprintf "%s,%s@%s" first.Label second.Label label, points ]

    let families =
        [ for op, f in
              [ "regularizedBeta", (fun (a: float[]) -> Special.regularizedBeta a[0] a[1] a[2])
                "regularizedBetaComplement", (fun (a: float[]) -> Special.regularizedBetaComplement a[0] a[1] a[2]) ] do
              for range, points in ranges do
                  yield
                      { Op = op
                        Range = range
                        Inputs = points
                        Apply = f }
          for op, f in
              [ "inverseRegularizedBeta", (fun (a: float[]) -> Special.inverseRegularizedBeta a[0] a[1] a[2])
                "inverseRegularizedBetaComplement",
                (fun (a: float[]) -> Special.inverseRegularizedBetaComplement a[0] a[1] a[2]) ] do
              for range, points in inverseRanges do
                  yield
                      { Op = op
                        Range = range
                        Inputs = points
                        Apply = f } ]

    if not samplesOnly then
        // Timed by the function and the pair of bands, every placement of the pair in one pass.
        let bandsOf (f: Family) =
            f.Range.Substring(0, f.Range.IndexOf '@')

        printfn ""
        printfn "### The incomplete beta function below a parameter sum of 128 (Phase 655): ns per value"
        printfn ""
        printfn "| function and the parameters' bands | sample | ns per value |"
        printfn "|---|---:|---:|"

        for (op, pairOfBands), members in families |> List.groupBy (fun f -> f.Op, bandsOf f) do
            let inputs = members |> List.map (fun f -> f.Inputs) |> Array.concat
            let ns, _ = perValue runs inputs.Length (pass inputs members.Head.Apply)
            printfn "| %s:%s | %d | %.1f |" op pairOfBands inputs.Length ns

    printfn ""
    printfn "BEGIN beta-below-samples"

    for f in families do
        for a in f.Inputs do
            printfn "%s:%s %s %s" f.Op f.Range (a |> Array.map hex |> String.concat " ") (hex (f.Apply a))

    printfn "END beta-below-samples"
