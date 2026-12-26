/// Phase 30 - texts read as a number, with the answer every host gives: a cast to int, a cast to float, and
/// the slice `datePart` takes of a text. The suite holds the evaluator on .NET to each answer, and the node
/// leg (`Node/PooledLawNode.fs`) prints what the evaluator compiled to JavaScript answers for the same list.
/// Fable-clean.
module Fuaran.Compute.Tests.TextNumberSample

open Fuaran.Core
open Fuaran.Compute

type Read =
    | ToInt
    | ToFloat
    | Part of string

/// One text on both sides of the spaces that are no ASCII white space: the no-break space, the em space and
/// the byte order mark.
let private besideOtherSpaces (text: string) : string list =
    [ for space in [ "\u00a0"; "\u2003"; "\ufeff" ] do
          space + text
          text + space ]

/// Each read, a text, and the cell it answers; `None` where the text is refused.
let cases: (Read * string * Cell option) list =
    [ for text, value in
          [ "7", 7
            "-5", -5
            "+5", 5
            "007", 7
            " \t\n\u000b\u000c\r7\r\u000c\u000b\n\t ", 7
            "2147483647", 2147483647
            "-2147483648", -2147483648 ] do
          ToInt, text, Some(Int value)

      for text in
          [ "1_000"
            "1_"
            "_1"
            "1__0"
            "0x10"
            "0X1f"
            "0b11"
            "0o17"
            "+0x10"
            "-0x1"
            "0xFFFFFFFF"
            "2147483648"
            "5\u0000"
            "5\u0000\u0000"
            "5 \u0000" ]
          @ besideOtherSpaces "7" do
          ToInt, text, None

      for text, value in
          [ ".5", 0.5
            "5.", 5.0
            "1e3", 1000.0
            "1.5E-3", 0.0015
            " \t\n\u000b\u000c\r1.5\r\u000c\u000b\n\t ", 1.5
            "-0", -0.0
            "1e999", infinity
            "-1e999", -infinity
            "1e-999", 0.0
            "-1e-999", -0.0
            "NaN", nan
            "nan", nan
            "-NaN", nan
            "+nAn", nan
            "Infinity", infinity
            "infinity", infinity
            "+Infinity", infinity
            "-Infinity", -infinity
            // Around a word, and not around a number, .NET takes every space Unicode names; the byte order
            // mark is not one.
            "\u00a0NaN\u2003", nan
            "\u0085-infinity\u3000", -infinity ] do
          ToFloat, text, Some(Float value)

      for text in
          [ "1_000"
            "1_"
            "_1"
            "1_0.5"
            "1e1_0"
            "1._5"
            "0x10"
            "0X1f"
            "0b11"
            "0o17"
            "0xFFFFFFFF"
            "0x1p3"
            "inf"
            "- NaN"
            "\ufeffNaN"
            "."
            "1e"
            "5\u0000"
            "1.5\u0000\u0000"
            "NaN\u0000" ]
          @ besideOtherSpaces "7" do
          ToFloat, text, None

      for part, text, value in
          [ "year", "2024-05-01", 2024
            "year", "0000-05-01", 0
            // No calendar is asked for: a part is its digits.
            "month", "2026-13-01", 13
            "day", "2026-02-31", 31
            "day", "2024/05/07 and more", 7 ] do
          Part part, text, Some(Int value)

      for part, text in
          [ "year", "0x10-05-01"
            "year", "1_00-05-01"
            "year", "0b11-05-01"
            "year", "202\u0000-05-01"
            "month", "2024-5_-01"
            "month", "2024-_5-01"
            "month", "2024-\u00a05-01"
            "month", "2024-5\u0000-01"
            "day", "2024-05-1_"
            "day", "2024-05-\u00a01"
            "day", "2024-05-1\u0000"
            // Phase 32: no sign, no white space, and no digit but ASCII's.
            "year", "+024-05-01"
            "year", "-024-05-01"
            "year", " 024-05-01"
            "month", "2024--5-01"
            "month", "2024-+5-01"
            "month", "2024- 5-01"
            "month", "2024-5 -01"
            "month", "2024-\t5-01"
            "month", "2024-0\u0665-01"
            "month", "\u00e92024-12-25"
            "day", "\u20ac2024-12-25"
            "day", "2024\U0001F60012-25"
            "day", "2024-05-1 "
            "day", "2024-05--1"
            "day", "2024-05-\uff11\uff12" ] do
          Part part, text, None ]

/// The read as an expression over the string column `s`.
let expr (read: Read) : ColExpr =
    match read with
    | ToInt -> Cast(IntType, Col "s")
    | ToFloat -> Cast(FloatType, Col "s")
    | Part part -> ApplyFn(DatePart, [ Lit(Str part); Col "s" ])

/// The refusal of a text the read does not take.
let refusal (read: Read) (text: string) : EvalError =
    match read with
    | ToInt -> TypeError("cannot cast '" + text + "' to int")
    | ToFloat -> TypeError("cannot cast '" + text + "' to float")
    | Part _ -> TypeError("datePart: unparseable component in '" + text + "'")

/// An answer as one line of text. A NaN and a negative zero are named, as `=` between floats tells neither
/// from what it is not.
let describe (answer: Result<Cell, EvalError>) : string =
    let shown =
        match answer with
        | Ok(Float f) when System.Double.IsNaN f -> "float NaN"
        | Ok(Float f) when f = 0.0 && 1.0 / f < 0.0 -> "float -0"
        | Ok(Float f) when System.Double.IsInfinity f -> if f > 0.0 then "float Infinity" else "float -Infinity"
        | Ok(Float f) -> "float " + Canonical.write Rendering.CrossHost (JFloat f)
        | Ok(Int i) -> "int " + string i
        | Ok other -> sprintf "%A" other
        | Error(TypeError message) -> "TypeError " + message
        | Error e -> DataFrame.errorString e

    Canonical.write Rendering.CrossHost (JStr shown)

/// What a pipeline of one `Derive` answers for a read over one text.
let inPipeline (expr: ColExpr) (text: string) : Result<Cell, EvalError> =
    match Column.ofCells "s" StringType [ Str text ] with
    | Error e -> failwithf "the source column did not build: %A" e
    | Ok source ->
        { Schema = [ Field.create "s" StringType ]
          Columns = [ source ] }
        |> DataFrame.evalPipeline [ Derive("v", expr) ]
        |> Result.map (fun t -> t |> Table.tryColumn "v" |> Option.get |> Column.toCells |> List.head)

/// Every case's answer on this host, a line each.
let render () : string =
    cases
    |> List.map (fun (read, text, _) -> describe (inPipeline (expr read) text))
    |> String.concat "\n"
