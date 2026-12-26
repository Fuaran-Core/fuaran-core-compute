/// Phase 376 — the worker pool held to its laws (`PooledLaw`) on both hosts the gate runs: on .NET
/// over workers on the thread pool, and under node over `worker_threads` (the node leg: the harness
/// beside this file in `Node/` compiled with Fable and run, every job and reply through a structured
/// clone). Both run every law: the pool's answers are the sequential member's, step by step and over
/// whole pipelines, with the caller draining beside the workers and with the workers alone; the
/// shifted and swapped pools go red; and, under node, a realm without cross-origin isolation refuses
/// the opt-in and answers as the sequential member does.
module Fuaran.Compute.Tests.PooledLawTests

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Expecto
open Fuaran.Core
open Fuaran.Compute

/// A worker on the .NET thread pool: each job runs on a task, through the worker's side of the pool
/// (`WorkerPool.serveWith`) with the span named `span`, and replies from that task.
let private inProcess (span: string) () : MorselWorker =
    let handler = ref (fun (_: obj) -> ())

    { new MorselWorker with
        member _.Post message =
            let handle = handler.Value
            Task.Run(fun () -> handle message) |> ignore

        member _.Listen hear =
            handler.Value <- WorkerPool.serveWith (PooledLaw.spanOf span) hear

        member _.Stop() = () }

/// Run `fileName arguments` in `cwd`, answering its exit code and its output.
let private run (fileName: string) (arguments: string) (cwd: string) : int * string =
    let psi = ChildProcess.redirected fileName arguments
    psi.WorkingDirectory <- cwd
    use p = Process.Start psi
    let err = p.StandardError.ReadToEndAsync()
    let out = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, out + err.Result

/// The lines the node leg printed for one family.
let private underNode (transcript: string[]) (family: string) : string[] =
    let first = Array.IndexOf(transcript, "BEGIN " + family)
    let last = Array.IndexOf(transcript, "END " + family)
    Expect.isTrue (first >= 0 && last > first) ("the node leg printed " + family)
    transcript[first + 1 .. last - 1]

/// The node leg's lines for each family are the ones beside it, which .NET rendered, line for line. Every
/// line of every family that differs is named, so a red says all that is wrong and not the first of it.
let private answersAlike (transcript: string[]) (families: (string * string) list) : unit =
    let differing =
        [ for family, rendered in families do
              let onDotnet = rendered.Replace("\r\n", "\n").Split('\n')
              let underNode = underNode transcript family

              Expect.equal
                  underNode.Length
                  onDotnet.Length
                  (family + ": the node leg printed a line for each of .NET's")

              for here, there in Array.zip onDotnet underNode do
                  if here <> there then
                      sprintf "%s\n  .NET  %s\n  node  %s" family here there ]

    if not differing.IsEmpty then
        failtestf "%d answers differ under node\n%s" differing.Length (String.Join("\n", differing))

/// Every pipeline of a family round-trips its wire.
let private roundTrips (family: string) (rendered: string) : unit =
    Expect.all
        (rendered.Split '\n')
        (fun line -> line.Contains " round-trips ")
        (sprintf "every %s pipeline round-trips its wire on .NET" family)

/// The committed vector files the node leg runs, each with the entries that are no pipeline and why. An
/// entry is named here or it runs: one that is neither is red.
let private vectorFiles: (string * string list) list =
    [ "dataframe-parity.json", []
      "transform-laws.json",
      // A `columnOp` entry holds a column operation, which `ColumnOps` applies and no pipeline step does.
      [ "column-op-0-setCell-decimal"
        "column-op-1-setCell-int-into-decimal"
        "column-op-2-setCell-int-into-float"
        "column-op-3-setCell-float-into-decimal-refused"
        "column-op-4-setCell-decimal-into-float-refused"
        "column-op-5-setCell-decimal-into-int-refused"
        "column-op-6-setColumn-decimal"
        "column-op-7-insertColumn-decimal"
        "column-op-8-appendRows-decimal"
        // A `delta` entry holds two tables and the difference between them, and nothing to evaluate.
        "delta-0-decimal-edit"
        "delta-1-decimal-key-removed-and-added"
        "delta-2-null-filled-with-a-decimal"
        "delta-3-quiet" ] ]

/// The node leg ran every entry of a vector file but the ones named as no pipeline. The ids are counted here
/// from the file by another reader, so an entry the leg lost is red though both hosts lost it alike.
let private everyEntryRan (json: string) (notPipelines: string list) (underNode: string[]) : unit =
    use file = Text.Json.JsonDocument.Parse json

    let ids =
        [ for v in file.RootElement.GetProperty("vectors").EnumerateArray() -> v.GetProperty("id").GetString() ]

    let named (kind: string) =
        [ for line in underNode do
              if line.StartsWith(kind + " ", StringComparison.Ordinal) then
                  line.Split(' ')[1] ]

    Expect.equal (named "not-a-pipeline") notPipelines "the entries the node leg did not run are the ones named here"
    Expect.equal (named "run") (ids |> List.except notPipelines) "the node leg ran every other entry"

    Expect.isEmpty
        (underNode
         |> Array.filter (fun line -> line.EndsWith(" UNREADABLE", StringComparison.Ordinal)))
        "every entry's input was read"

    Expect.equal
        (Array.last underNode)
        (sprintf "count: %d run, %d not a pipeline" (ids.Length - notPipelines.Length) notPipelines.Length)
        "the node leg's count"

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Phase 376 - the worker pool"
        [ testCase "the pool's laws hold on .NET, over workers on the thread pool"
          <| fun () ->
              let lines = ResizeArray<string>()
              let held = PooledLaw.laws inProcess 3 lines.Add |> Async.RunSynchronously
              Expect.isTrue held (String.Join("\n", lines))

          testCase "a host that has not opted in reaches no pool"
          <| fun () ->
              WorkerPool.optOut ()
              Expect.isFalse (WorkerPool.isActive ()) "not opted in"

              let frame = Frame.ofTable (MorselHandOffLaw.rowTable 100_000)
              let step = Filter(Binary(Gt, Binary(Add, Col "a", Col "b"), Lit(Int 500)))
              Expect.isNone (DataFrame.pooledStep Map.empty frame step) "no pool, no pooled step"

          // The node leg (Phase 376): the same laws under the JavaScript host, over real workers and
          // shared memory. It needs the repository's own Fable (the tool manifest pins it) and node
          // on PATH; it fails, not skips, without them, because the gate claims the leg.
          testCase "the pool's laws hold under node, over worker_threads (Fable)"
          <| fun () ->
              let root = Snapshots.repoFile ""
              let laws = Path.Combine(OwnedConformance.root (), "laws")

              let project =
                  Path.Combine(root, "tests", "Fuaran.Core.Compute.Tests", "Node", "PooledLawNode.fsproj")

              let key =
                  Convert
                      .ToHexString(Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes root))
                      .Substring(0, 12)
                      .ToLowerInvariant()

              // Keyed on the checkout, so two checkouts never wipe each other's output. The layout
              // under it mirrors the repository's, because Fable writes each linked source at its
              // path relative to the project: the suite's law files land beside the output
              // directory, not under it, and a mirrored root keeps them inside the scratch area.
              let scratch = Path.Combine(Path.GetTempPath(), "fuaran-compute-pooled-node-" + key)
              let out = Path.Combine(scratch, "tests", "Fuaran.Core.Compute.Tests", "Node")

              if Directory.Exists scratch then
                  Directory.Delete(scratch, true)

              Directory.CreateDirectory out |> ignore

              try
                  let code, transcript =
                      run "dotnet" (sprintf "fable \"%s\" -o \"%s\" --noCache" project out) root

                  Expect.equal code 0 ("the Fable compile of the node leg failed:\n" + transcript)
                  // The emitted modules are ECMAScript modules, whatever node version runs them.
                  File.WriteAllText(Path.Combine(scratch, "package.json"), "{ \"type\": \"module\" }")
                  let code, transcript = run "node" (sprintf "PooledLawNode.js \"%s\"" laws) out
                  Expect.equal code 0 ("the node leg's laws failed:\n" + transcript)
                  Expect.stringContains transcript "pooled laws under node: held" "the node leg ran to its end"

                  let lines = transcript.Replace("\r\n", "\n").Split('\n')
                  let seeded = TransformVectorSample.seededRender ()
                  let int64s = TransformVectorSample.int64Render ()
                  roundTrips "seeded" seeded
                  roundTrips "int64" int64s

                  let vectors =
                      [ for file, notPipelines in vectorFiles do
                            let json = File.ReadAllText(Path.Combine(laws, file))
                            everyEntryRan json notPipelines (underNode lines file)
                            file, LawVectorFile.render json ]

                  answersAlike
                      lines
                      ([ // Phase 592 — the regression vectors: the estimates, the statistics, the decimal
                         // outputs and the refusals.
                         "fit-vectors", TransformVectorSample.fitRender ()
                         // Phase 621 — the seeded steps' vectors: every draw, assignment, centre, replicate
                         // and interval.
                         "seeded-vectors", seeded
                         // Phase 895 - the 64-bit integer vectors: under node an int64 is a BigInt.
                         "int64-vectors", int64s
                         // Phase 852 - every row a downsampling keeps, over the declared series and a long
                         // drawn one.
                         "downsample-vectors", TransformVectorSample.downsampleRender ()
                         // Phase 604 - every declared pipeline's hash, or its refusal (the corpus holds the
                         // same hashes).
                         "pipeline-hash", PipelineHashSample.render ()
                         // Phase 603 — the pipeline tree's law document: every lifted tree, content address,
                         // applied edit, refusal and derived script.
                         "pipeline-tree-vectors", PipelineTreeVectors.render ()
                         // Phase 30 - texts read as a number, each answer held on .NET by `DataFrame.TextNumbers`.
                         "text-numbers", TextNumberSample.render ()
                         // Phase 32 - the substr cuts, each answer held on .NET by `DataFrame.TextRules`.
                         "text-cuts", TextRuleSample.renderCuts ()
                         // Phase 32 - upper and lower of every code point, each answer held on .NET to the
                         // published table by `DataFrame.CaseTable`.
                         "text-cases", TextRuleSample.renderCases () ]
                       // Phase 30 - every pipeline of the committed vector files: the verdict, the table and
                       // the refusal's class.
                       @ vectors)
              finally
                  try
                      Directory.Delete(scratch, true)
                  with _ ->
                      () ]
