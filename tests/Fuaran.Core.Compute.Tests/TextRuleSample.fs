/// Phase 32 - the `substr` cuts, with the answer every host gives, and `upper` and `lower` over every code
/// point. Each cut is held on .NET through every path that evaluates a call, and the node leg
/// (`Node/PooledLawNode.fs`) prints what the evaluator compiled to JavaScript answers for both. Fable-clean.
module Fuaran.Compute.Tests.TextRuleSample

open Fuaran.Core
open Fuaran.Compute

type Answer =
    | Text of string
    /// Refused: the cut at this position would split a character.
    | Splits of position: int

/// One UTF-16 unit. A string literal cannot hold half of a surrogate pair.
let private unit (code: int) : string = string (char code)

let private astral = "\U0001F600"

/// `é` is unit 0, `€` unit 1, the emoji units 2 and 3, `b` unit 4.
let private mixed = "\u00e9\u20ac" + astral + "b"

/// A text, a start, a length, and what `substr` answers.
let cuts: (string * int * int * Answer) list =
    [ // Beside the emoji, and the whole of it.
      mixed, 0, 2, Text "\u00e9\u20ac"
      mixed, 2, 2, Text astral
      mixed, 2, 3, Text(astral + "b")
      mixed, 4, 1, Text "b"
      mixed, 0, 4, Text("\u00e9\u20ac" + astral)
      mixed, 2, 0, Text ""
      mixed, 4, 0, Text ""
      // Clamped, and beside the emoji after it.
      mixed, 0, 99, Text mixed
      mixed, 2, 99, Text(astral + "b")
      mixed, 99, 1, Text ""
      mixed, -1, 2, Text "\u00e9\u20ac"
      mixed, 2, -1, Text ""
      mixed, 1, System.Int32.MaxValue, Text("\u20ac" + astral + "b")
      mixed, System.Int32.MinValue, 1, Text "\u00e9"
      "", 0, 1, Text ""
      astral, 2, 1, Text ""
      // Inside it: at the start, at the end, at both, with no length, and after the clamping.
      mixed, 3, 1, Splits 3
      mixed, 3, 2, Splits 3
      mixed, 2, 1, Splits 3
      mixed, 0, 3, Splits 3
      mixed, 3, 0, Splits 3
      mixed, 3, -1, Splits 3
      mixed, 3, 99, Splits 3
      mixed, -1, 3, Splits 3
      astral, 1, 1, Splits 1
      astral + astral, 1, 2, Splits 1
      astral + astral, 0, 3, Splits 3
      // Half a pair that stands alone in the text is cut as any other unit is.
      "a" + unit 0xD83D + "b", 1, 1, Text(unit 0xD83D)
      "a" + unit 0xDE00 + "b", 1, 1, Text(unit 0xDE00)
      "a" + unit 0xD83D, 2, 1, Text ""
      unit 0xDE00 + unit 0xD83D, 1, 1, Text(unit 0xD83D)
      unit 0xD83D + astral, 0, 1, Text(unit 0xD83D)
      unit 0xD83D + astral, 2, 1, Splits 2
      astral + unit 0xDE00, 2, 1, Text(unit 0xDE00) ]

/// The cut as an expression over the string column `s`.
let expr (start: int) (length: int) : ColExpr =
    ApplyFn(Substr, [ Col "s"; Lit(Int start); Lit(Int length) ])

let expected (answer: Answer) : Result<Cell, EvalError> =
    match answer with
    | Text t -> Ok(Str t)
    | Splits position ->
        Error(
            TypeError(
                "substr: a cut at position "
                + string position
                + " splits a character above U+FFFF"
            )
        )

/// A text as its UTF-16 units, so half a pair is seen for what it is.
let units (s: string) : string =
    [ for c in s -> string (int c) ] |> String.concat " "

/// What this host answers for every cut, a line each.
let renderCuts () : string =
    cuts
    |> List.map (fun (text, start, length, _) ->
        match TextNumberSample.inPipeline (expr start length) text with
        | Ok(Str s) -> "text " + units s
        | other -> TextNumberSample.describe other)
    |> String.concat "\n"

// ---- upper and lower ----

/// The upper and the lower case of each text, through the evaluator: what this host answers.
let evaluated (texts: string list) : (string * string) list =
    let source =
        match Column.ofCells "s" StringType (texts |> List.map Str) with
        | Ok column ->
            { Schema = [ Field.create "s" StringType ]
              Columns = [ column ] }
        | Error e -> failwithf "the source column did not build: %A" e

    let pipeline =
        [ Derive("u", ApplyFn(Upper, [ Col "s" ]))
          Derive("l", ApplyFn(Lower, [ Col "s" ])) ]

    match DataFrame.evalPipeline pipeline source with
    | Ok answers ->
        let texts (name: string) =
            answers
            |> Table.tryColumn name
            |> Option.get
            |> Column.toCells
            |> List.map (function
                | Str s -> s
                | other -> sprintf "%A" other)

        List.zip (texts "u") (texts "l")
    | Error e -> failwith (DataFrame.errorString e)

/// A code point as text, half a surrogate pair included.
let ofCodePoint (cp: int) : string =
    if cp < 0x10000 then
        unit cp
    else
        unit (0xD800 + ((cp - 0x10000) >>> 10))
        + unit (0xDC00 + ((cp - 0x10000) &&& 0x3FF))

/// Texts in which another mapping would write a letter as two, or read its place in the word.
let private words =
    [ "stra\u00dfe"
      "\u0130stanbul"
      "\u0131\u0130iI"
      "\u039f\u0394\u039f\u03a3 \u03bf\u03b4\u03bf\u03c2"
      "\ufb01\ufb03\u0149\u0390\u1e9e"
      "\u01c4\u01c5\u01c6"
      "\U00010428\U00010400\U0001F600z"
      "a" + unit 0xD801 + "\u00e9" + unit 0xDC28 + unit 0xD801 + "z"
      "plain ASCII, 0123 [\\]^_`{|}~"
      "" ]

/// What this host answers for each word, then for each code point it moves, the halves of the pairs included, a
/// line each; and last, how many it moved.
let renderCases () : string =
    let line (text: string) (upper: string, lower: string) =
        units text + " | " + units upper + " | " + units lower

    let moved =
        [ for block in 0..0x10F do
              let texts = [ for cp in block * 0x1000 .. block * 0x1000 + 0xFFF -> ofCodePoint cp ]

              for text, (upper, lower) in List.zip texts (evaluated texts) do
                  if upper <> text || lower <> text then
                      line text (upper, lower) ]

    List.map2 line words (evaluated words)
    @ moved
    @ [ "moved: " + string moved.Length ]
    |> String.concat "\n"
