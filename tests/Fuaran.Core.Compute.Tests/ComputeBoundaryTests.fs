/// The compute boundary, held from this side (Phase 259, mirroring the Fuaran.Core repository's own
/// test from Phase 257).
///
/// The substrate's test refuses an UPWARD reference: no spine assembly may reach the compute layer.
/// This one holds the other half of the same line. The five packages this repository produces stand
/// on four substrate packages — `Fuaran.Core.Column` and `Fuaran.Core.Wire` (the table and the
/// canonical JSON the dataframe is built over), `Fuaran.Core.OpStream` (which records columnar edits)
/// and `Fuaran.Core.Conformance` (the kit the dataframe families extend) — and on the two kernels
/// below those, `Fuaran.Core.Unit` and `Fuaran.Core.Text`, and they take each by PACKAGE, never by
/// project. A further substrate reference, or a reference to anything that is not a public package,
/// is a design question for a seam, not a line to add to a project file.
///
/// Phase 281 is the one such question answered so far: the registered pipeline query pairs the
/// substrate's `Query` declaration with a pipeline, so `Fuaran.Compute.PipelineQuery` (and
/// the families' package, through its law family) takes `Fuaran.Core.Query` and, with it,
/// `Fuaran.Core.Function`. The widening is held PER PROJECT (`allowedFor`), so the dataframe layer
/// itself still stands on the four. Phase 603 is the second: a pipeline tree is a Core tree edited by
/// the skeleton ops, so `Fuaran.Compute.PipelineTree` alone takes `Fuaran.Core.Tree` and
/// `Fuaran.Core.Ops`.
///
/// Phase 806 (D806.1) drew a second line. The pinned mathematics (`Fuaran.Compute.Solvers`,
/// `.Elementary`, `.Distributions`, `.LinearAlgebra`, `.Regression`) and the geometric algebra
/// (`Fuaran.Compute.GeometricAlgebra`, `.GeometricAlgebraOps`) left this repository for two of their
/// own, under the same ids. The dataframe takes Regression and Distributions BY PACKAGE (`mathFor`),
/// and no project, project reference or source anywhere in this tree may produce one of the seven
/// again (`returned`): a second producer of one id is two packages that claim one name.
///
/// Two readings, because each misses what the other sees:
///
///   * the PROJECT FILES — every project under `src/`: its `PackageReference`s must name only
///     FSharp.Core, the substrate it is allowed and the mathematics it is allowed, and its
///     `ProjectReference`s only the other compute projects;
///   * the BUILT ASSEMBLIES — each compute dll's assembly-reference table, read from its metadata
///     (without loading it). The compiler writes a reference there for every assembly a compiled
///     construct actually uses, so an `open` that resolved against an assembly arriving TRANSITIVELY
///     (the kit brings most of the substrate with it) shows up here even though no project file names
///     it.
module Fuaran.Compute.Tests.ComputeBoundaryTests

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open System.Xml.Linq
open Expecto

/// The assemblies this repository produces: the dataframe and the four packages over it.
let compute: Set<string> =
    set
        [ "Fuaran.Compute.DataFrame"
          "Fuaran.Compute.ColumnOps"
          "Fuaran.Compute.Conformance"
          // Phase 281: the registered pipeline query.
          "Fuaran.Compute.PipelineQuery"
          // Phase 603: a pipeline as a Core tree, above DataFrame; it takes Tree and Ops (`allowedFor`).
          "Fuaran.Compute.PipelineTree"
          // Phase 623: the pipeline's method cards, above DataFrame; it takes the card record (`mathFor`).
          "Fuaran.Compute.DataFrame.Describe" ]

/// The pinned mathematics, produced since Phase 806 by its own repository on its own version line
/// (D806.1), and pinned here by the one `FuaranComputeMathVersion` property.
let math: Set<string> =
    set
        [ "Fuaran.Compute.Solvers"
          "Fuaran.Compute.Elementary"
          "Fuaran.Compute.Distributions"
          "Fuaran.Compute.LinearAlgebra"
          "Fuaran.Compute.Regression" ]

/// The geometric algebra, produced since Phase 806 by its own repository (D806.1). Nothing in the
/// dataframe strand reads it, so no project here takes it, by package or otherwise.
let geometry: Set<string> =
    set [ "Fuaran.Compute.GeometricAlgebra"; "Fuaran.Compute.GeometricAlgebraOps" ]

/// The seven ids this repository produced until Phase 806 and produces no longer.
let moved: Set<string> = Set.union math geometry

/// The substrate packages the compute strand stands on — and nothing above them. `Fuaran.Core.Unit`
/// is BELOW the four, not above: a schema field carries a unit of measure, so `Fuaran.Core.Column`
/// stands on it and every assembly that reads a `Field` references it (Phase 423), and since Phase 429
/// the dataframe also names it by package, for the unit algebra its evaluator checks and composes
/// column units through. `Fuaran.Core.Text` is below them
/// too: since Core `0.40.0` it is the kernel `Wire` and `OpStream` stand on (hashing, digests, the
/// string escape), so an assembly that uses either references it.
let allowedSubstrate: Set<string> =
    set
        [ "Fuaran.Core.Column"
          "Fuaran.Core.Wire"
          "Fuaran.Core.OpStream"
          "Fuaran.Core.Conformance"
          "Fuaran.Core.Unit"
          "Fuaran.Core.Text" ]

/// The designed widenings, per project. The first (Phase 281): the registered pipeline query pairs the
/// substrate's `Query` declaration with a pipeline, so it takes `Fuaran.Core.Query` — and, through
/// it, `Fuaran.Core.Function`, whose `Deferred` envelope a dispatch answers in. The dataframe
/// families' package uses both through that package's law family. No other project may: the
/// dataframe layer itself stays on the four.
let allowedFor: Map<string, Set<string>> =
    let query = set [ "Fuaran.Core.Query"; "Fuaran.Core.Function" ]

    // Phase 603: the second designed widening. A pipeline tree is a Core tree edited by the skeleton
    // ops, so `Fuaran.Compute.PipelineTree` takes `Fuaran.Core.Tree` (the witnesses, the walks, the
    // fresh ids) and `Fuaran.Core.Ops` (the engine, the footprint, the diff). No other project may.
    let tree = set [ "Fuaran.Core.Tree"; "Fuaran.Core.Ops" ]

    Map.ofList
        [ "Fuaran.Compute.PipelineQuery", query
          "Fuaran.Compute.Conformance", query
          "Fuaran.Compute.PipelineTree", tree ]

let private allowedSubstrateOf (project: string) : Set<string> =
    match Map.tryFind project allowedFor with
    | Some extra -> Set.union allowedSubstrate extra
    | None -> allowedSubstrate

/// The mathematics a project names BY PACKAGE (Phase 806): the dataframe's `Fit` folds over
/// Regression (which brings LinearAlgebra, Elementary and the solvers with it), and a `Predict`
/// interval reads its quantile from Distributions. No other project names one; any of them may USE a
/// type those bring (the assembly rule admits the five), because the dataframe's own surface carries
/// them.
///
/// Phase 623 (D623.1): the pipeline's method cards take the card record, its derivation and its roster
/// law from `Fuaran.Compute.Describe`, which the mathematics' repository produces on the same pinned
/// line, by package; no second card record is written here. That project alone names it, and its
/// built assembly alone may reference it (`assemblyViolations` admits a project's own `mathFor`).
let mathFor: Map<string, Set<string>> =
    Map.ofList
        [ "Fuaran.Compute.DataFrame", set [ "Fuaran.Compute.Regression"; "Fuaran.Compute.Distributions" ]
          "Fuaran.Compute.DataFrame.Describe", set [ "Fuaran.Compute.Describe" ] ]

let private mathOf (project: string) : Set<string> =
    Map.tryFind project mathFor |> Option.defaultValue Set.empty

/// The only non-substrate package a shipped project may take.
let allowedOther: Set<string> = set [ "FSharp.Core" ]

// ---------------------------------------------------------------------------
//  the pure rules, so each has a go-red
// ---------------------------------------------------------------------------

/// A project's references that break the line: a package outside the allowed set, or a project
/// outside this repository's own. `(project, offending reference)` pairs.
let violations (projects: Map<string, string list * string list>) : (string * string) list =
    [ for KeyValue(name, (packages, projectRefs)) in projects do
          for p in packages do
              if
                  not (
                      Set.contains p (allowedSubstrateOf name)
                      || Set.contains p allowedOther
                      || Set.contains p (mathOf name)
                  )
              then
                  yield name, "package " + p

          for r in projectRefs do
              if not (Set.contains r compute) then
                  yield name, "project " + r ]

/// A built assembly's references into the Fuaran family that break the line: any `Fuaran.*`
/// assembly that is neither one of this repository's, nor the pinned mathematics, nor one the
/// assembly is allowed. The geometric algebra is never admitted.
let assemblyViolations (refs: Map<string, string list>) : (string * string) list =
    [ for KeyValue(name, rs) in refs do
          for r in rs do
              if
                  r.StartsWith("Fuaran.", StringComparison.Ordinal)
                  && not (
                      Set.contains r compute
                      || Set.contains r math
                      || Set.contains r (mathOf name)
                      || Set.contains r (allowedSubstrateOf name)
                  )
              then
                  yield name, r ]

/// One project file anywhere in the tree, as the return rule reads it: where it is, the assembly
/// and package it would produce (each defaulting to the file name, as the SDK does), and the file
/// names of the projects it references.
type ProjectFacts =
    { Path: string
      Produces: Set<string>
      ProjectRefs: string list }

/// A declaration of a moved package's namespace or module at the head of a source file.
let private movedDeclaration: Regex =
    let ids = moved |> Seq.map Regex.Escape |> String.concat "|"
    Regex(@"^\s*(?:namespace|module)\s+(?:rec\s+)?(" + ids + @")(?:\.|\s|$)", RegexOptions.Multiline)

/// The ways one of the seven can return as a project of this repository (Phase 806, D806.1):
/// a project that would produce it (its file name, `AssemblyName` or `PackageId`); a project
/// reference to one; a source that declares its namespace or module. A `PackageReference` to one is
/// how it is CONSUMED and is not a return; the project rule above says which project may.
/// `(where, what)` pairs.
let returned (projects: ProjectFacts list) (sources: (string * string) list) : (string * string) list =
    [ for p in projects do
          for id in Set.intersect p.Produces moved do
              yield p.Path, "produces " + id

          for r in p.ProjectRefs do
              if Set.contains r moved then
                  yield p.Path, "project reference to " + r

      for path, text in sources do
          for m in movedDeclaration.Matches text do
              yield path, "declares " + m.Groups[1].Value ]

/// Central pins of the seven that break the line: a geometric id pinned at all (nothing here reads
/// the geometry), or a mathematics id pinned on anything but the one `FuaranComputeMathVersion`
/// property (this repository's own `<Version>` names packages it produces, which these are not).
/// `(id, version)` pairs, from `Directory.Packages.props`.
let pinViolations (pins: (string * string) list) : (string * string) list =
    [ for id, version in pins do
          if Set.contains id geometry then
              yield id, version
          elif Set.contains id math && version <> "$(FuaranComputeMathVersion)" then
              yield id, version ]

// ---------------------------------------------------------------------------
//  reading the tree
// ---------------------------------------------------------------------------

let private srcDir () = Snapshots.repoFile "src"

/// The project file for an assembly name under `src/` — `.fsproj`, or `.csproj` should a C# project
/// return (the src/ roster check below then names it).
let private projectFileOf (name: string) : string option =
    [ ".fsproj"; ".csproj" ]
    |> List.map (fun ext -> Path.Combine(srcDir (), name, name + ext))
    |> List.tryFind File.Exists

/// The `PackageReference` ids and the `ProjectReference` targets (as assembly names) a project file
/// names — read as XML, so a name in a COMMENT is not read as a reference.
let private referencesOf (projectFile: string) : string list * string list =
    let elements = XDocument.Load(projectFile).Descendants() |> Seq.toList

    let includes (local: string) =
        elements
        |> List.filter (fun e -> e.Name.LocalName = local)
        |> List.choose (fun e ->
            match e.Attribute(XName.Get "Include") with
            | null -> None
            | a -> Some a.Value)

    includes "PackageReference",
    includes "ProjectReference"
    |> List.map (fun p -> Path.GetFileNameWithoutExtension(p.Replace('\\', '/')))

/// Every project under `src/`, with its references.
let private projectReferences () : Map<string, string list * string list> =
    Directory.GetDirectories(srcDir ())
    |> Array.choose (fun d ->
        let name = Path.GetFileName d
        projectFileOf name |> Option.map (fun p -> name, referencesOf p))
    |> Map.ofArray

/// The directories the return rule does not walk: build output, package restores (Fable copies a
/// package's sources into `fable_modules`, so a consumed package's own declarations sit there), and
/// any dot directory (`.git`, `.fable`, `.config`).
let private skipped (dir: string) =
    let name = Path.GetFileName dir

    name.StartsWith(".", StringComparison.Ordinal)
    || List.contains name [ "bin"; "obj"; "node_modules"; "fable_modules" ]

/// Every file under the repository root with one of the extensions, outside the skipped directories,
/// as (path relative to the root, full path).
let private filesUnderRoot (extensions: string list) : (string * string) list =
    let root = Snapshots.repoFile ""

    let rec walk (dir: string) =
        seq {
            for f in Directory.GetFiles dir do
                if List.contains (Path.GetExtension f) extensions then
                    yield Path.GetRelativePath(root, f).Replace('\\', '/'), f

            for d in Directory.GetDirectories dir do
                if not (skipped d) then
                    yield! walk d
        }

    walk root |> Seq.toList

/// What a project file would produce and what it references, for the return rule: its file name,
/// and its `AssemblyName` and `PackageId` where it sets them (read as XML, so a COMMENT is not read).
let private factsOf (relPath: string) (projectFile: string) : ProjectFacts =
    let elements = XDocument.Load(projectFile).Descendants() |> Seq.toList

    let values (local: string) =
        elements
        |> List.filter (fun e -> e.Name.LocalName = local)
        |> List.map (fun e -> e.Value.Trim())

    { Path = relPath
      Produces =
        set (
            Path.GetFileNameWithoutExtension projectFile :: values "AssemblyName"
            @ values "PackageId"
        )
      ProjectRefs = snd (referencesOf projectFile) }

/// The central pins `Directory.Packages.props` declares, as (id, version as written).
let private centralPins () : (string * string) list =
    XDocument.Load(Snapshots.repoFile "Directory.Packages.props").Descendants()
    |> Seq.filter (fun e -> e.Name.LocalName = "PackageVersion")
    |> Seq.choose (fun e ->
        match e.Attribute(XName.Get "Include"), e.Attribute(XName.Get "Version") with
        | null, _
        | _, null -> None
        | i, v -> Some(i.Value, v.Value))
    |> Seq.toList

/// The assembly-reference table of a built dll, read from the metadata so nothing is loaded.
let internal referencedAssemblies (dllPath: string) : string list =
    use stream = File.OpenRead dllPath
    use pe = new PEReader(stream)
    let md = pe.GetMetadataReader()

    [ for h in md.AssemblyReferences -> md.GetString((md.GetAssemblyReference h).Name) ]

/// The built dll for a compute assembly: the copy beside this suite (the suite references all five),
/// otherwise the project's own build output (`PublicSurfaceTests.assemblyFor`, the surface gate's own
/// locator).
let private builtAssembly (name: string) : Result<string, string> =
    let local = Path.Combine(AppContext.BaseDirectory, name + ".dll")

    if File.Exists local then
        Ok local
    else
        match projectFileOf name with
        | None -> Error(sprintf "%s: no project under src/" name)
        | Some p ->
            PublicSurfaceTests.assemblyFor (Snapshots.repoFile "") (Path.GetRelativePath(Snapshots.repoFile "", p)) name

let private render (pairs: (string * string) list) : string =
    pairs |> List.map (fun (s, c) -> s + " -> " + c) |> String.concat "; "

[<Tests>]
let tests =
    testList
        "Compute boundary"
        [

          testCase "the project rule goes red on a sixth substrate package, a private package and a project reference"
          <| fun _ ->
              let clean =
                  Map.ofList
                      [ "Fuaran.Compute.DataFrame", ([ "FSharp.Core"; "Fuaran.Core.Column"; "Fuaran.Core.Wire" ], [])
                        "Fuaran.Compute.ColumnOps", ([ "Fuaran.Core.OpStream" ], [ "Fuaran.Compute.DataFrame" ]) ]

              Expect.isEmpty (violations clean) "a clean graph breaks nothing"

              let above =
                  clean
                  |> Map.add "Fuaran.Compute.DataFrame" ([ "Fuaran.Core.Column"; "Fuaran.Core.Propagation" ], [])

              Expect.equal
                  (violations above)
                  [ "Fuaran.Compute.DataFrame", "package Fuaran.Core.Propagation" ]
                  "a substrate package above the four is a violation"

              let privatePackage =
                  clean
                  |> Map.add "Fuaran.Compute.DataFrame" ([ "Fuaran.Core.Column"; "Acme.Internal" ], [])

              Expect.equal
                  (violations privatePackage)
                  [ "Fuaran.Compute.DataFrame", "package Acme.Internal" ]
                  "a package outside the allowed set is a violation, whatever it is"

              let byProject =
                  clean |> Map.add "Fuaran.Compute.DataFrame" ([], [ "Fuaran.Core.Column" ])

              Expect.equal
                  (violations byProject)
                  [ "Fuaran.Compute.DataFrame", "project Fuaran.Core.Column" ]
                  "the substrate taken by PROJECT is a violation — it is taken by package"

              // Phase 281: the widening is per project. The pipeline query may take Query; the
              // dataframe layer may not.
              let pipelineQuery =
                  clean
                  |> Map.add "Fuaran.Compute.PipelineQuery" ([ "Fuaran.Core.Query" ], [ "Fuaran.Compute.DataFrame" ])

              Expect.isEmpty (violations pipelineQuery) "the pipeline query takes the substrate's Query"

              let queryInDataFrame =
                  clean
                  |> Map.add "Fuaran.Compute.DataFrame" ([ "Fuaran.Core.Column"; "Fuaran.Core.Query" ], [])

              Expect.equal
                  (violations queryInDataFrame)
                  [ "Fuaran.Compute.DataFrame", "package Fuaran.Core.Query" ]
                  "the dataframe layer taking Query is a violation"

          // Phase 806 (D806.1): the mathematics is taken by package, by the project that needs it.
          testCase "the project rule admits the dataframe's mathematics by package and nothing else of the seven"
          <| fun _ ->
              let dataFrame =
                  Map.ofList
                      [ "Fuaran.Compute.DataFrame",
                        ([ "FSharp.Core"
                           "Fuaran.Core.Column"
                           "Fuaran.Compute.Regression"
                           "Fuaran.Compute.Distributions" ],
                         []) ]

              Expect.isEmpty (violations dataFrame) "the dataframe takes Regression and Distributions by package"

              Expect.equal
                  (violations (
                      dataFrame
                      |> Map.add
                          "Fuaran.Compute.ColumnOps"
                          ([ "Fuaran.Compute.Regression" ], [ "Fuaran.Compute.DataFrame" ])
                  ))
                  [ "Fuaran.Compute.ColumnOps", "package Fuaran.Compute.Regression" ]
                  "a project the table does not name may not take the mathematics"

              Expect.equal
                  (violations (Map.ofList [ "Fuaran.Compute.DataFrame", ([ "Fuaran.Compute.GeometricAlgebra" ], []) ]))
                  [ "Fuaran.Compute.DataFrame", "package Fuaran.Compute.GeometricAlgebra" ]
                  "the geometry is no project's"

              Expect.equal
                  (violations (Map.ofList [ "Fuaran.Compute.DataFrame", ([], [ "Fuaran.Compute.Regression" ]) ]))
                  [ "Fuaran.Compute.DataFrame", "project Fuaran.Compute.Regression" ]
                  "the mathematics taken by PROJECT is a violation — it has no project here"

          testCase "the assembly rule goes red on a transitive substrate assembly and stays quiet on the rest"
          <| fun _ ->
              let refs =
                  Map.ofList
                      [ "Fuaran.Compute.Conformance",
                        [ "System.Runtime"
                          "FSharp.Core"
                          "Fuaran.Core.Conformance"
                          "Fuaran.Compute.DataFrame"
                          "Fuaran.Compute.LinearAlgebra"
                          "Fuaran.Core.Tree" ] ]

              Expect.equal
                  (assemblyViolations refs)
                  [ "Fuaran.Compute.Conformance", "Fuaran.Core.Tree" ]
                  "an assembly the kit brings transitively is a violation once compiled code uses it"

              Expect.equal
                  (assemblyViolations (
                      Map.ofList [ "Fuaran.Compute.DataFrame", [ "Fuaran.Compute.GeometricAlgebraOps" ] ]
                  ))
                  [ "Fuaran.Compute.DataFrame", "Fuaran.Compute.GeometricAlgebraOps" ]
                  "a built assembly reading the geometry is a violation"

          testCase "every project under src/ takes the substrate by package, and only the four"
          <| fun _ ->
              let projects = projectReferences ()

              Expect.equal
                  (projects |> Map.keys |> Set.ofSeq)
                  compute
                  "src/ holds exactly this repository's own projects"

              let found = violations projects

              Expect.isEmpty
                  found
                  (sprintf
                      "project(s) under src/ reference outside the line: %s. The compute strand stands on Column, Wire, OpStream and Conformance, taken by package, and the dataframe on the pinned mathematics, taken by package; anything more is a seam to design, not a reference to add."
                      (render found))

              // Not vacuous: the reader does find the packages a project names.
              let dataFramePackages = projects["Fuaran.Compute.DataFrame"] |> fst
              Expect.contains dataFramePackages "Fuaran.Core.Column" "DataFrame's package references name Column"

              Expect.equal
                  (dataFramePackages |> List.filter (fun p -> Set.contains p moved) |> Set.ofList)
                  mathFor["Fuaran.Compute.DataFrame"]
                  "DataFrame takes exactly Regression and Distributions of the seven, by package"

          testCase "no built compute assembly references a substrate assembly above the four, or the geometry"
          <| fun _ ->
              let refs =
                  [ for name in compute ->
                        match builtAssembly name with
                        | Ok dll -> name, referencedAssemblies dll
                        | Error e -> failtestf "%s" e ]
                  |> Map.ofList

              let found = assemblyViolations refs

              Expect.isEmpty
                  found
                  (sprintf
                      "built compute assembly(ies) reference a Fuaran assembly outside the line: %s. The compiler writes a reference for every assembly a compiled construct uses, so a type that arrived transitively through the kit lands here even though no project file names it."
                      (render found))

              // Not vacuous: each reads the substrate it is built over, and the dataframe the mathematics.
              for name, below in
                  [ "Fuaran.Compute.DataFrame", "Fuaran.Core.Column"
                    "Fuaran.Compute.DataFrame", "Fuaran.Compute.Regression"
                    "Fuaran.Compute.DataFrame", "Fuaran.Compute.Distributions"
                    "Fuaran.Compute.ColumnOps", "Fuaran.Core.OpStream"
                    "Fuaran.Compute.Conformance", "Fuaran.Core.Conformance"
                    "Fuaran.Compute.PipelineQuery", "Fuaran.Core.Query" ] do
                  Expect.contains refs[name] below (sprintf "%s references %s" name below)

          // Phase 806 (D806.1): the seven left for repositories of their own, under the same ids. A second
          // producer of one of them, here, would be two packages claiming one name on the registry.
          testCase
              "the return rule goes red on a project, a project reference and a source that bring one of the seven back"
          <| fun _ ->
              let project path produces refs =
                  { Path = path
                    Produces = set produces
                    ProjectRefs = refs }

              let clean =
                  [ project
                        "src/Fuaran.Compute.DataFrame/Fuaran.Compute.DataFrame.fsproj"
                        [ "Fuaran.Compute.DataFrame" ]
                        [] ]

              let declares (id: string) = "namespace " + id

              Expect.isEmpty
                  (returned clean [ "src/A.fs", "namespace Fuaran.Compute\nopen Fuaran.Compute.Regression\n" ])
                  "a project of the strand and a source that OPENS a moved namespace bring nothing back"

              Expect.equal
                  (returned
                      (project
                          "src/Fuaran.Compute.Solvers/Fuaran.Compute.Solvers.fsproj"
                          [ "Fuaran.Compute.Solvers" ]
                          []
                       :: clean)
                      [])
                  [ "src/Fuaran.Compute.Solvers/Fuaran.Compute.Solvers.fsproj", "produces Fuaran.Compute.Solvers" ]
                  "a project named for one is red"

              Expect.equal
                  (returned [ project "tests/Kit/Kit.fsproj" [ "Kit"; "Fuaran.Compute.GeometricAlgebra" ] [] ] [])
                  [ "tests/Kit/Kit.fsproj", "produces Fuaran.Compute.GeometricAlgebra" ]
                  "a project anywhere in the tree whose PackageId or AssemblyName is one is red"

              Expect.equal
                  (returned [ project "benchmarks/B/B.fsproj" [ "B" ] [ "Fuaran.Compute.LinearAlgebra" ] ] [])
                  [ "benchmarks/B/B.fsproj", "project reference to Fuaran.Compute.LinearAlgebra" ]
                  "a project reference to one is red"

              Expect.equal
                  (returned clean [ "src/E.fs", "// copied\n" + declares "Fuaran.Compute.Elementary" + "\n" ])
                  [ "src/E.fs", "declares Fuaran.Compute.Elementary" ]
                  "a source declaring one's namespace is red"

              Expect.equal
                  (returned clean [ "src/O.fs", "module " + "Fuaran.Compute.GeometricAlgebraOps.Ops\n" ])
                  [ "src/O.fs", "declares Fuaran.Compute.GeometricAlgebraOps" ]
                  "a source declaring a module inside one is red"

              Expect.isEmpty
                  (returned clean [ "src/S.fs", declares "Fuaran.Compute.SolversExtra" + "\n" ])
                  "a name that only STARTS with one is not one"

          testCase "no project, project reference or source in this tree produces one of the seven"
          <| fun _ ->
              let projects =
                  filesUnderRoot [ ".fsproj"; ".csproj" ]
                  |> List.map (fun (rel, full) -> factsOf rel full)

              let sources =
                  filesUnderRoot [ ".fs"; ".fsi"; ".fsx" ]
                  |> List.map (fun (rel, full) -> rel, File.ReadAllText full)

              let found = returned projects sources

              Expect.isEmpty
                  found
                  (sprintf
                      "the tree brings back a package it no longer produces: %s. Fuaran.Compute.Solvers, Elementary, Distributions, LinearAlgebra and Regression are produced by fuaran-compute-math, GeometricAlgebra and GeometricAlgebraOps by fuaran-compute-geometric-algebra (D806.1); take one by package, at FuaranComputeMathVersion, never as a project of this repository."
                      (render found))

              // Not vacuous: the walk reads the tree's projects and sources, and the reader finds a
              // project's references.
              Expect.isTrue
                  (projects
                   |> List.exists (fun p -> Set.contains "Fuaran.Compute.DataFrame" p.Produces))
                  "the walk reads the dataframe's project"

              Expect.isTrue
                  (projects
                   |> List.exists (fun p -> List.contains "Fuaran.Compute.DataFrame" p.ProjectRefs))
                  "the walk reads project references"

              Expect.isTrue
                  (sources
                   |> List.exists (fun (rel, _) -> rel.StartsWith("src/", StringComparison.Ordinal)))
                  "the walk reads the sources under src/"

          testCase "the seven are pinned on the mathematics property alone, and the geometry not at all"
          <| fun _ ->
              let pins = centralPins ()

              Expect.isEmpty
                  (pinViolations pins)
                  "Directory.Packages.props pins a moved id on another version, or pins the geometry"

              Expect.isTrue
                  (pins
                   |> List.exists (fun (id, v) -> id = "Fuaran.Compute.Regression" && v = "$(FuaranComputeMathVersion)"))
                  "the reader finds the dataframe's Regression pin"

              Expect.equal
                  (pinViolations
                      [ "Fuaran.Compute.Regression", "$(FuaranComputeMathVersion)"
                        "Fuaran.Compute.Distributions", "0.54.0"
                        "Fuaran.Compute.GeometricAlgebra", "$(FuaranComputeMathVersion)" ])
                  [ "Fuaran.Compute.Distributions", "0.54.0"
                    "Fuaran.Compute.GeometricAlgebra", "$(FuaranComputeMathVersion)" ]
                  "a literal version and a geometry pin are each named" ]
