module Fuaran.Compute.Tests.SelectTestsTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open Expecto

let private findRoot () =
    let rec climb (d: DirectoryInfo) =
        if isNull (box d) then
            failtest "could not locate Fuaran.Core.Compute.slnx above the test binary"
        elif File.Exists(Path.Combine(d.FullName, "Fuaran.Core.Compute.slnx")) then
            d.FullName
        else
            climb d.Parent

    climb (DirectoryInfo(AppContext.BaseDirectory))

let private runSelector (paths: string list) : JsonDocument =
    let root = findRoot ()

    let tmp =
        Path.Combine(Path.GetTempPath(), "fuaran-compute-sel-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory tmp |> ignore

    try
        let pathsFile = Path.Combine(tmp, "paths.txt")
        let outFile = Path.Combine(tmp, "manifest.json")
        File.WriteAllLines(pathsFile, paths, UTF8Encoding(false))

        let psi = ProcessStartInfo("pwsh")
        psi.WorkingDirectory <- root
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.StandardOutputEncoding <- UTF8Encoding(false)
        psi.StandardErrorEncoding <- UTF8Encoding(false)
        psi.ArgumentList.Add "-NoProfile"
        psi.ArgumentList.Add "-File"
        psi.ArgumentList.Add "tools/select-tests.ps1"
        psi.ArgumentList.Add "--paths"
        psi.ArgumentList.Add pathsFile
        psi.ArgumentList.Add "--out"
        psi.ArgumentList.Add outFile

        use proc = Process.Start psi
        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        proc.WaitForExit()

        Expect.equal proc.ExitCode 0 (sprintf "select-tests.ps1 exited %d:\n%s\n%s" proc.ExitCode stdout stderr)
        Expect.isTrue (File.Exists outFile) "selector writes the manifest JSON file"
        JsonDocument.Parse(File.ReadAllText(outFile, UTF8Encoding(false)))
    finally
        try
            Directory.Delete(tmp, true)
        with _ ->
            ()

let private selectedUnitNames (doc: JsonDocument) : string list =
    match doc.RootElement.TryGetProperty "units" with
    | true, arr when arr.ValueKind = JsonValueKind.Array ->
        [ for item in arr.EnumerateArray() -> item.GetProperty("unit").GetString() ]
    | _ -> []

[<Tests>]
let tests =
    testList
        "SelectTests"
        [ test "a decision or README change is unforced and selects the package-roster and census lists" {
              use doc = runSelector [ "README.md" ]
              let hasForced, _ = doc.RootElement.TryGetProperty "forced"
              Expect.isFalse hasForced "README-only changes stay on the selected lane"
              let units = selectedUnitNames doc
              Expect.contains units "Package roster" "selects Package roster"
              Expect.contains units "Proofs.Ladder" "selects Proofs.Ladder"
              Expect.contains units "Compute boundary" "includes the always-on boundary check"
          }

          test "a leaf package change selects its suite and contract checks without forcing the full lane" {
              let treePath = "src/" + "Fuaran.Compute.PipelineTree" + "/PipelineTree.fs"
              use doc = runSelector [ treePath ]
              let hasForced, _ = doc.RootElement.TryGetProperty "forced"
              Expect.isFalse hasForced "PipelineTree stays under the blast-radius ceiling"
              let units = selectedUnitNames doc
              Expect.contains units "Phase 603 - pipeline tree" "selects the pipeline tree's suite"
              Expect.contains units "Public surface" "selects Public surface"
              Expect.contains units "Wire surface" "selects Wire surface"
              Expect.isFalse (List.contains "Scaling" units) "skips Scaling / clock leg on an unrelated leaf package"
          }

          test "a deep spine change (DataFrame) escalates via the 50% blast-radius guard to forced" {
              let dfPath = "src/" + "Fuaran.Compute.DataFrame" + "/DataFrame.fs"
              use doc = runSelector [ dfPath ]
              let hasForced, forced = doc.RootElement.TryGetProperty "forced"
              Expect.isTrue hasForced "DataFrame changes force the full lane"
              Expect.equal (forced.GetProperty("rule").GetString()) "blast-radius >= 50%" "names the blast-radius rule"
          }

          test "a build or gate-script change forces the full lane immediately" {
              use doc = runSelector [ "Directory.Build.props" ]
              let hasForced, forced = doc.RootElement.TryGetProperty "forced"
              Expect.isTrue hasForced "Directory.Build.props forces the full lane"
              Expect.equal (forced.GetProperty("path").GetString()) "Directory.Build.props" "names the forcing path"
          } ]
