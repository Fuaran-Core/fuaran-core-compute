namespace Fuaran.Compute

// ============================================================================
//  What each scalar, aggregate and window function answers, by the types it reads (Phase 623,
//  docs/decisions/D0623.1.md). DERIVED, never typed: each function is evaluated over a one-row (or
//  two-row) table holding a value of every column type, and the type of the column it answers is
//  read off the result. A card states the line this module writes; a text never states a type.
//
//  A combination of argument types is admitted when some value of those types is answered, and the
//  line names every type answered (two where the answer turns on a value, as pow's does on the sign
//  of its exponent). A combination no value of the probe is answered at is refused; the refusal it
//  answers is on the card's refusal list, which the suite holds against the evaluator.
// ============================================================================

open System
open Fuaran.Core
open Microsoft.FSharp.Reflection

/// What a function answers for one combination of argument types: the types it answers, in the
/// order `PipelineTyping.types` names them, or none.
type internal Typed =
    | Answers of string list
    | Refused

/// The evaluator a typing is read from: the dataframe's own, or the suite's changed one.
type internal Evaluator = Transform list -> Table -> Result<Table, EvalError>

module internal PipelineTyping =

    /// The column types a line names, in its order, each with the values a probe reads it at: each
    /// number at both signs and interleaved with the others' (pow answers by the sign of its exponent,
    /// and least and greatest by which value wins), and a string that names a date part as well as one
    /// that reads as a date.
    let types: (string * ColumnType * Cell list) list =
        [ "int32", IntType, [ Int 2; Int -1 ]
          "int64", Int64Type, [ Int64 3L; Int64 -4L ]
          "float", FloatType, [ Float 2.5; Float -3.5 ]
          "decimal", DecimalType, [ Decimal "2.25"; Decimal "-4.5" ]
          "string", StringType, [ Str "year"; Str "2020-03-01" ]
          "boolean", BoolType, [ Bool true ]
          "date", DateType, [ Date "2020-03-01" ]
          "timestamp", TimestampType TimeUnit.Seconds, [ Timestamp "2020-03-01T10:00:00Z" ] ]

    /// The type names, in a line's order.
    let names: string list = types |> List.map (fun (n, _, _) -> n)

    /// A column type's name in a line.
    let nameOf (t: ColumnType) : string =
        match t with
        | IntType -> "int32"
        | Int64Type -> "int64"
        | FloatType -> "float"
        | DecimalType -> "decimal"
        | StringType -> "string"
        | BoolType -> "boolean"
        | DateType -> "date"
        | TimestampType _ -> "timestamp"

    let private tableOf (cols: (string * ColumnType * Cell list) list) : Table =
        { Schema = cols |> List.map (fun (n, t, _) -> Field.create n t)
          Columns =
            cols
            |> List.map (fun (n, t, cs) ->
                match Column.ofCells n t cs with
                | Ok c -> c
                | Error e -> failwithf "the typing probe's column %s cannot be built: %A" n e) }

    /// The type of the column a pipeline answers, or none where it refuses (or throws).
    let private answered (eval: Evaluator) (steps: Transform list) (t: Table) (column: string) : string option =
        try
            match eval steps t with
            | Ok r ->
                r.Schema
                |> List.tryFind (fun f -> f.Name = column)
                |> Option.map (fun f -> nameOf f.Type)
            | Error _ -> None
        with _ ->
            None

    let private typed (outcomes: string option list) : Typed =
        let got = outcomes |> List.choose id

        if got.IsEmpty then
            Refused
        else
            Answers(names |> List.filter (fun n -> List.contains n got))

    let rec private product (xs: 'a list list) : 'a list list =
        match xs with
        | [] -> [ [] ]
        | h :: t ->
            [ for x in h do
                  for rest in product t -> x :: rest ]

    let private one = tableOf [ "u", IntType, [ Int 0 ] ]

    let private apply (eval: Evaluator) (f: ScalarFn) (args: Cell list) =
        answered eval [ Derive("z", ApplyFn(f, args |> List.map Lit)) ] one "z"

    /// The number of arguments a scalar function is read at, and whether it takes any number: its one
    /// admitted count of one to three, or two where it admits more than one count.
    let arity (eval: Evaluator) (f: ScalarFn) : int * bool =
        let admits n =
            try
                match eval [ Derive("z", ApplyFn(f, List.replicate n (Lit(Int 2)))) ] one with
                | Error(ArityError _) -> false
                | _ -> true
            with _ ->
                true

        match [ 1; 2; 3 ] |> List.filter admits with
        | [ n ] -> n, false
        | _ -> 2, true

    /// A scalar function's answer for every combination of its arguments' types.
    let scalar (eval: Evaluator) (f: ScalarFn) : (string list * Typed) list =
        let n, _ = arity eval f

        product (List.replicate n types)
        |> List.map (fun combo ->
            combo |> List.map (fun (name, _, _) -> name),
            product (combo |> List.map (fun (_, _, vs) -> vs))
            |> List.map (apply eval f)
            |> typed)

    /// Whether an aggregate reads a weight: it answers no column type without one.
    let private aggregateOver (eval: Evaluator) (f: AggFn) (weight: string option) =
        types
        |> List.map (fun (name, t, vs) ->
            [ name ],
            vs
            |> List.map (fun v ->
                answered
                    eval
                    [ GroupBy(
                          [],
                          [ { Name = "r"
                              Fn = f
                              Of = "c"
                              Weight = weight } ]
                      ) ]
                    (tableOf [ "c", t, [ v; v ]; "w", FloatType, [ Float 1.0; Float 2.0 ] ])
                    "r")
            |> typed)

    /// Whether an aggregate needs a weight column: it answers no column type without one.
    let weighted (eval: Evaluator) (f: AggFn) : bool =
        aggregateOver eval f None |> List.forall (fun (_, a) -> a = Refused)

    /// An aggregate's answer for every type of the column it reads (with a float weight, where it
    /// needs one).
    let aggregate (eval: Evaluator) (f: AggFn) : (string list * Typed) list =
        aggregateOver eval f (if weighted eval f then Some "w" else None)

    /// A window function's answer for every type of the column it reads, ordered by an int32 column.
    let window (eval: Evaluator) (f: WindowFn) : (string list * Typed) list =
        types
        |> List.map (fun (name, t, vs) ->
            [ name ],
            vs
            |> List.map (fun v ->
                answered
                    eval
                    [ Window
                          { PartitionBy = []
                            OrderBy = [ "o", SortDir.Asc ]
                            Fn = f
                            Of = "c"
                            As = "r" } ]
                    (tableOf [ "o", IntType, [ Int 1; Int 2 ]; "c", t, [ v; v ] ])
                    "r")
            |> typed)

    // ---- the line ------------------------------------------------------------------------------

    let private listed (xs: string list) =
        match List.rev xs with
        | [] -> ""
        | [ x ] -> x
        | last :: rest -> String.concat ", " (List.rev rest) + " and " + last

    let private either (xs: string list) =
        match List.rev xs with
        | [] -> ""
        | [ x ] -> x
        | last :: rest -> String.concat ", " (List.rev rest) + " or " + last

    let private words = Map.ofList [ 1, "one"; 2, "two"; 3, "three" ]

    /// The sentence a card states its answer types in. One argument: each type and what it answers,
    /// the refused ones together. More: each admitted combination, in order, and every other refused.
    let line (lead: string) (rows: (string list * Typed) list) : string =
        let admitted =
            rows
            |> List.choose (fun (k, a) ->
                match a with
                | Answers ts -> Some(k, ts)
                | Refused -> None)

        let refused =
            rows
            |> List.choose (fun (k, a) ->
                match a with
                | Refused -> Some k
                | Answers _ -> None)

        let single = rows |> List.forall (fun (k, _) -> k.Length = 1)

        let answers ts = either ts

        let body =
            match admitted |> List.map snd |> List.distinct with
            | [ ts ] when refused.IsEmpty ->
                sprintf
                    "%s of any type answer%s %s"
                    (if single then "a column" else "arguments")
                    (if single then "s" else "")
                    (answers ts)
            | _ when single ->
                let said =
                    admitted
                    |> List.map (fun (k, ts) -> sprintf "%s answers %s" k.Head (answers ts))

                let rest =
                    match refused with
                    | [] -> []
                    | [ k ] -> [ sprintf "%s is refused" k.Head ]
                    | ks -> [ sprintf "%s are refused" (listed (ks |> List.map List.head)) ]

                String.concat "; " (said @ rest)
            | _ ->
                let said =
                    admitted
                    |> List.map (fun (k, ts) -> sprintf "(%s) answers %s" (String.concat ", " k) (answers ts))

                String.concat "; " said
                + (if refused.IsEmpty then
                       ""
                   else
                       "; every other combination is refused")

        sprintf "%s: %s." lead body

    let private caseNamed<'T> (token: string) : 'T option =
        FSharpType.GetUnionCases typeof<'T>
        |> Array.tryFind (fun c -> String.Equals(c.Name, token, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun c ->
            let args =
                c.GetFields()
                |> Array.map (fun f -> if f.PropertyType = typeof<int> then box 2 else null)

            FSharpValue.MakeUnion(c, args) :?> 'T)

    /// The typing line of a card's operation, or none for a card that is no function.
    let lineOf (eval: Evaluator) (operation: string) : string option =
        match operation.Split '.' with
        | [| "ScalarFn"; token |] ->
            caseNamed<ScalarFn> token
            |> Option.map (fun f ->
                let n, many = arity eval f

                let lead =
                    if many then
                        "Answer type, read at two arguments, by their types in order"
                    elif n = 1 then
                        "Answer type, by the argument's type"
                    else
                        sprintf "Answer type, by the %s arguments' types in order" words.[n]

                line lead (scalar eval f))
        | [| "AggFn"; token |] ->
            caseNamed<AggFn> token
            |> Option.map (fun f ->
                let lead =
                    if weighted eval f then
                        "Answer type, by the type of the column it reads (with a float weight)"
                    else
                        "Answer type, by the type of the column it reads"

                line lead (aggregate eval f))
        | [| "WindowFn"; token |] ->
            caseNamed<WindowFn> token
            |> Option.map (fun f -> line "Answer type, by the type of the column it reads" (window eval f))
        | _ -> None

    /// The typing lines of the given operations, by operation.
    let lines (eval: Evaluator) (operations: string list) : Map<string, string> =
        operations
        |> List.choose (fun op -> lineOf eval op |> Option.map (fun l -> op, l))
        |> Map.ofList
