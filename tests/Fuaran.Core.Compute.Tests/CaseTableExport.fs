/// Phase 32 (D32.1) - the generator of the case table `upper` and `lower` answer from, and the tests that hold it.
///
/// One command writes three files from one named version of the Unicode data: the published table
/// (`conformance/unicode/case-mapping.json`), which a host reads without building anything; its checksum beside it
/// (`pin.json`); and the evaluator's compact copy (`src/Fuaran.Compute.DataFrame/CaseTable.fs`).
module Fuaran.Compute.Tests.CaseTableExport

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open Fuaran.Compute

// ---- What the table is made from ----

let private unicodeVersion = "16.0.0"

let private sourceUrl = "https://www.unicode.org/Public/16.0.0/ucd/UnicodeData.txt"

/// The one file the generator takes.
let private sourceSha256 =
    "ff58e5823bd095166564a006e47d111130813dcf8bf234ef79fa51a870edb48f"

// ---- The files ----

let private command =
    "dotnet run --project tests/Fuaran.Core.Compute.Tests -- --emit-case-table <UnicodeData.txt>"

let private publishedPath = "conformance/unicode/case-mapping.json"
let private pinPath = "conformance/unicode/pin.json"
let private codePath = "src/Fuaran.Compute.DataFrame/CaseTable.fs"

let private sha256 (bytes: byte[]) : string =
    bytes |> SHA256.HashData |> Convert.ToHexString |> _.ToLowerInvariant()

let private committed (path: string) : byte[] =
    File.ReadAllBytes(Snapshots.repoFile path)

/// A letter and the one it maps to.
type private Pair = int * int

/// A run of letters: the first, the last, the step between two of them, and what is added to each.
type private Run = int * int * int * int

/// The simple mappings of the Unicode data: field 12 is a character's upper case, field 13 its lower.
let private readSource (path: string) : (string * Pair list) list =
    let bytes = File.ReadAllBytes path

    if sha256 bytes <> sourceSha256 then
        failwithf "%s is not the file at %s: its sha256 is %s, not %s" path sourceUrl (sha256 bytes) sourceSha256

    let characters =
        Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
        |> Array.map _.Split(';')
        |> List.ofArray

    let column (name: string) (field: int) =
        name,
        [ for fields in characters do
              let cp = Convert.ToInt32(fields[0], 16)

              if fields[field] <> "" then
                  cp, Convert.ToInt32(fields[field], 16) ]

    [ column "upper" 12; column "lower" 13 ]

let private published (tables: (string * Pair list) list) : string =
    let pairs (name: string) =
        tables
        |> List.find (fst >> (=) name)
        |> snd
        |> List.map (fun (cp, answer) -> sprintf "    [%d, %d]" cp answer)
        |> String.concat ",\n"

    [ "{"
      """  "family": "case-mapping/v1","""
      """  "_": "What `upper` and `lower` answer, a character at a time: each pair is a code point and the one it maps to, in decimal and in ascending order. A code point in no pair maps to itself. A surrogate pair is one character, and half of one maps to itself. The pairs are the source's simple mappings (fields 12 and 13), all of them. Generated: do not edit.","""
      sprintf """  "unicodeVersion": "%s",""" unicodeVersion
      sprintf """  "source": "%s",""" sourceUrl
      sprintf """  "sourceSha256": "%s",""" sourceSha256
      """  "upper": ["""
      pairs "upper"
      "  ],"
      """  "lower": ["""
      pairs "lower"
      "  ]"
      "}"
      "" ]
    |> String.concat "\n"

let private pin (publishedText: string) : string =
    [ "{"
      """  "family": "case-mapping/v1","""
      """  "files": ["""
      sprintf """    { "file": "case-mapping.json", "sha256": "%s" }""" (sha256 (Encoding.UTF8.GetBytes publishedText))
      "  ]"
      "}"
      "" ]
    |> String.concat "\n"

/// The pairs as runs, each as long as it can be: neighbours one or two apart that move by the same amount.
let private runsOf (pairs: Pair list) : Run list =
    ([], pairs)
    ||> List.fold (fun runs (cp, answer) ->
        let delta = answer - cp

        match runs with
        | (first, last, step, d) :: rest when d = delta && cp - last <= 2 && (first = last || cp - last = step) ->
            (first, cp, cp - last, d) :: rest
        | _ -> (cp, cp, 1, delta) :: runs)
    |> List.rev

/// The pairs a table's runs hold, in the order it holds them.
let private pairsIn (runs: Run seq) : Pair list =
    [ for first, last, step, delta in runs do
          for cp in first..step..last do
              cp, cp + delta ]

let private code (tables: (string * Pair list) list) : string =
    let table (name: string, pairs: Pair list) =
        let runs = runsOf pairs

        [ ""
          sprintf "/// %d letters in %d runs." pairs.Length runs.Length
          sprintf "let %s: (int * int * int * int)[] =" name
          for i, (first, last, step, delta) in List.indexed runs do
              sprintf
                  "%s0x%X, 0x%X, %d, %d%s"
                  (if i = 0 then "    [| " else "       ")
                  first
                  last
                  step
                  delta
                  (if i = runs.Length - 1 then " |]" else "") ]

    [ "// GENERATED - do not edit. The command that writes this file, from the repository's root:"
      "//   " + command
      "// Source: Unicode " + unicodeVersion + ", " + sourceUrl
      "//"
      "// The pairs of `"
      + publishedPath
      + "` as runs (D32.1). A run is `first, last, step,"
      "// delta`: each letter from `first` to `last`, `step` apart, maps to itself plus `delta`. A character in no run"
      "// maps to itself. The runs are in order and do not overlap. The Unicode data's licence is in `NOTICE`."
      "module internal Fuaran.Compute.CaseTable"
      yield! List.collect table tables
      "" ]
    |> String.concat "\n"

/// Write the three files from the Unicode data at `path`, and answer where.
let write (path: string) : string list =
    let tables = readSource path
    let publishedText = published tables

    [ publishedPath, publishedText
      pinPath, pin publishedText
      codePath, code tables ]
    |> List.map (fun (file, text) ->
        let target = Snapshots.repoFile file
        Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
        File.WriteAllText(target, text)
        target)

// ---- The tests ----

/// The published pairs, read as a host reads them.
let private publishedPairs () : (string * Pair list) list =
    use document = JsonDocument.Parse(ReadOnlyMemory(committed publishedPath))

    [ for name in [ "upper"; "lower" ] do
          name,
          [ for pair in document.RootElement.GetProperty(name).EnumerateArray() do
                pair[0].GetInt32(), pair[1].GetInt32() ] ]

let private inCode: (string * Run[]) list =
    [ "upper", CaseTable.upper; "lower", CaseTable.lower ]

/// Every code point, the halves of the surrogate pairs included.
let private codePoints: int list = [ 0..0x10FFFF ]

/// A text mapped by the published pairs, read here apart from the evaluator's reader.
let private expected (pairs: Map<int, int>) (text: string) : string =
    let rec go (at: int) =
        [ if at < text.Length then
              let whole = Char.IsSurrogatePair(text, at) |> fun paired -> if paired then 2 else 1

              let cp =
                  if whole = 2 then
                      Char.ConvertToUtf32(text, at)
                  else
                      int text[at]

              TextRuleSample.ofCodePoint (pairs |> Map.tryFind cp |> Option.defaultValue cp)
              yield! go (at + whole) ]

    go 0 |> String.concat ""

/// The calls that would take a letter's case from the platform.
let private platformCase =
    Regex
        @"\b(ToUpper|ToLower|ToUpperInvariant|ToLowerInvariant|ToTitleCase|toUpperCase|toLowerCase|toLocaleUpperCase|toLocaleLowerCase)\b"

/// The lines that may: each writes the name of a case of a union, never a cell's text.
let private caseNames =
    [ "| Binary(op, a, b) -> (string op).ToLowerInvariant() + \"(\" + exprText a + \", \" + exprText b + \")\""
      "| ApplyFn(fn, xs) -> (string fn).ToLowerInvariant() + \"(\" + args xs + \")\"" ]

[<Tests>]
let tests =
    testList
        "DataFrame.CaseTable"
        [ testCase "the published table is the one its checksum names, whole and in order (Phase 32)"
          <| fun _ ->
              let text = Encoding.UTF8.GetString(committed publishedPath)
              let tables = publishedPairs ()

              Expect.equal
                  (Encoding.UTF8.GetString(committed pinPath))
                  (pin text)
                  ("the file is not the one pinned beside it; re-run `" + command + "`")

              Expect.equal text (published tables) "the file is what the generator writes of its own pairs"

              for name, pairs in tables do
                  Expect.isGreaterThan pairs.Length 1400 (name + " holds the mapping")
                  Expect.equal pairs (pairs |> List.sort |> List.distinctBy fst) (name + " is in order")
                  Expect.isEmpty (pairs |> List.filter (fun (cp, answer) -> cp = answer)) name

                  // `length` of a text does not move with its case.
                  Expect.isEmpty
                      (pairs |> List.filter (fun (cp, answer) -> (cp < 0x10000) <> (answer < 0x10000)))
                      (name + " keeps each character's length")

          testCase "the evaluator's table holds the published pairs, and no other (Phase 32)"
          <| fun _ ->
              let tables = publishedPairs ()
              Expect.equal [ for name, runs in inCode -> name, pairsIn runs ] tables "pair for pair"

              Expect.equal
                  (Encoding.UTF8.GetString(committed codePath))
                  (code tables)
                  ("the table was edited by hand; re-run `" + command + "`")

          testCase "upper and lower answer the published table over every code point (Phase 32)"
          <| fun _ ->
              let tables = publishedPairs () |> List.map (snd >> Map.ofList)

              let answers =
                  codePoints |> List.map TextRuleSample.ofCodePoint |> TextRuleSample.evaluated

              Expect.isEmpty
                  [ for cp, (upper, lower) in List.zip codePoints answers do
                        for pairs, answer in List.zip tables [ upper; lower ] do
                            let wanted = pairs |> Map.tryFind cp |> Option.defaultValue cp

                            if
                                not (String.Equals(answer, TextRuleSample.ofCodePoint wanted, StringComparison.Ordinal))
                            then
                                sprintf "U+%04X" cp ]
                  "code points the evaluator maps otherwise"

          testCase "a text is mapped a character at a time, at any length (Phase 32)"
          <| fun _ ->
              let tables = publishedPairs () |> List.map (snd >> Map.ofList)

              let letters =
                  tables
                  |> List.collect (Map.keys >> Seq.map TextRuleSample.ofCodePoint >> List.ofSeq)

              let ascii = String [| for i in 0..1299 -> char (i * 7 % 128) |]
              let high = string (char 0xD801)
              let low = string (char 0xDC00)

              let texts =
                  [ String.concat "" letters
                    String.concat "1" letters
                    String.concat "\U0001F600\u20ac" letters
                    "stra\u00dfe \u0130\u0131 \u039f\u0394\u039f\u03a3 \ufb01 \u01c5"
                    // Half a surrogate pair is no letter, whatever stands beside it, and does not hide one.
                    high
                    low
                    low + high
                    high + high + low + "a"
                    high + "a" + low
                    "A" + high
                    // ASCII is read a block at a time, so every length to past two blocks, and with one letter
                    // outside it last.
                    for length in [ 0..70 ] @ [ 511; 512; 513; 1024; 1300 ] do
                        ascii.Substring(0, length)
                        ascii.Substring(0, length) + "\u00e9" ]

              for text, (upper, lower) in List.zip texts (TextRuleSample.evaluated texts) do
                  Expect.equal
                      [ TextRuleSample.units upper; TextRuleSample.units lower ]
                      [ for pairs in tables -> TextRuleSample.units (expected pairs text) ]
                      (TextRuleSample.units (text.Substring(0, min 20 text.Length)))

          testCase "no source file takes the case of a text from the platform (Phase 32)"
          <| fun _ ->
              let sources =
                  Directory.GetFiles(Snapshots.repoFile "src", "*.fs", SearchOption.AllDirectories)
                  |> Array.filter (fun file -> not (Regex.IsMatch(file, @"[\\/](obj|bin)[\\/]")))

              let calls =
                  [ for file in sources do
                        for line in File.ReadLines file do
                            let line = line.Trim()

                            if not (line.StartsWith "//") && platformCase.IsMatch line then
                                line ]

              Expect.equal (List.sort calls) (List.sort caseNames) "a cell's text is read by `TextCase`"

          testCase "the running platform's own mapping, beside the table (Phase 32)"
          <| fun _ ->
              // Printed and never held: this answer moves with the machine, which is why the table is fixed.
              for (name, pairs), platform in
                  List.zip
                      (publishedPairs ())
                      [ (fun (s: string) -> s.ToUpperInvariant())
                        (fun (s: string) -> s.ToLowerInvariant()) ] do
                  let pairs = Map.ofList pairs

                  let differing =
                      [ for cp in codePoints do
                            let wanted =
                                pairs |> Map.tryFind cp |> Option.defaultValue cp |> TextRuleSample.ofCodePoint

                            if
                                not (
                                    String.Equals(
                                        platform (TextRuleSample.ofCodePoint cp),
                                        wanted,
                                        StringComparison.Ordinal
                                    )
                                )
                            then
                                sprintf "U+%04X" cp ]

                  printfn
                      "case table, %s: %d letters; %s answers %d otherwise: %s"
                      name
                      pairs.Count
                      Runtime.InteropServices.RuntimeInformation.OSDescription
                      differing.Length
                      (String.concat " " differing) ]
