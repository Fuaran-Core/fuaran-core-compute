/// Phase 30 - a committed vector file (`conformance/laws/`) read as a host reads it: each pipeline entry
/// decoded through the public codecs, evaluated, and its answer written as one line. Fable-clean: the node
/// leg (`Node/PooledLawNode.fs`) prints the same lines from the evaluator compiled to JavaScript, and the
/// suite holds them to the ones it computes on .NET.
module Fuaran.Compute.Tests.LawVectorFile

open Fuaran.Core
open Fuaran.Compute

let field (name: string) (el: JVal) : JVal option =
    match el with
    | JObj ms -> ms |> List.tryPick (fun (k, v) -> if k = name then Some v else None)
    | _ -> None

let str (name: string) (el: JVal) : string option =
    match field name el with
    | Some(JStr s) -> Some s
    | _ -> None

/// An `EvalError`'s class, spelled as its case is named: the token a vector's `expected.error`
/// carries, and the vocabulary every host's evaluator already mirrors.
let errorClass (e: EvalError) : string =
    let case, _ =
        Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(e, typeof<EvalError>)

    case.Name

/// The list parameters an entry's `input.listParams` binds, each element decoded as a literal's cell;
/// none where the entry has no such member.
let listBindings (input: JVal) : Result<(string * Cell list) list, string> =
    let all (results: Result<'a, string> list) : Result<'a list, string> =
        List.foldBack
            (fun r acc ->
                match r, acc with
                | Ok x, Ok xs -> Ok(x :: xs)
                | Error m, _
                | _, Error m -> Error m)
            results
            (Ok [])

    let cellOf (n: string) (c: JVal) =
        match DataFrameCodec.decodeExpr (JObj [ "$type", JStr "lit"; "cell", c ]) with
        | Ok(Lit cell) -> Ok cell
        | other -> Error(sprintf "a %s element did not decode as a cell (%A)" n other)

    match field "listParams" input with
    | None -> Ok []
    | Some(JObj members) ->
        members
        |> List.map (fun (n, cells) ->
            match cells with
            | JArr items -> items |> List.map (cellOf n) |> all |> Result.map (fun xs -> n, xs)
            | _ -> Error(sprintf "input.listParams.%s is not an array" n))
        |> all
    | Some _ -> Error "input.listParams is not an object"

/// What the evaluator answers for one pipeline entry: the verdict, then the result table's canonical wire
/// or the refusal's class.
let private answer (pipeline: string) (input: JVal) : string =
    match
        DataFrameCodec.decodePipeline pipeline, str "source" input |> Option.map ColumnCodec.decode, listBindings input
    with
    | Ok pipeline, Some(Ok(Embedded table)), Ok bindings ->
        match DataFrame.evalPipeline (Transform.substituteListParams (Map.ofList bindings) pipeline) table with
        | Ok t -> "ok " + ColumnCodec.encode (Embedded t)
        | Error e -> "error " + errorClass e
    | _ -> "UNREADABLE"

/// The entries of a vector file, one line each in the file's order: `run <id> <answer>` for an entry with an
/// `input.pipeline`, and `not-a-pipeline <id> <case>` for one without. The last line counts both kinds.
let render (json: string) : string =
    match Json.parse json |> Result.map (field "vectors") with
    | Ok(Some(JArr entries)) ->
        let lines =
            entries
            |> List.map (fun v ->
                let id = defaultArg (str "id" v) "(no id)"
                let input = defaultArg (field "input" v) (JObj [])

                match str "pipeline" input with
                | Some pipeline -> true, "run " + id + " " + answer pipeline input
                | None -> false, "not-a-pipeline " + id + " " + defaultArg (str "case" v) "(no case)")

        let ran = lines |> List.filter fst |> List.length

        (lines |> List.map snd)
        @ [ sprintf "count: %d run, %d not a pipeline" ran (lines.Length - ran) ]
        |> String.concat "\n"
    | _ -> "the file carries no vectors"
