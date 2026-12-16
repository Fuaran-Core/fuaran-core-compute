namespace Fuaran.Compute

open Fuaran.Core
open Fuaran.Compute.Regression
// The frame's vector cases, over Core's `ColumnData` cases of the same names (Phase 423).
open type Vec

/// Phase 355 — the pieces of the state's wire form that the seam itself reads: the digest, the
/// exact cell and table encodings, and the two halves of the key. Internal; `IncrementalCodec`
/// below is the public face.
module internal StateWire =

    // A DELIBERATE COPY of SHA-256 (FIPS 180-4), kept because this package references only the
    // column and wire packages and the substrate's digest lives above both. It hashes the UTF-8
    // bytes of a string, an unpaired surrogate as U+FFFD, and must stay VALUE-IDENTICAL to the
    // substrate's `Hash.sha256Hex`: the suite compares the two over a corpus that crosses the block
    // boundary. `uint32` only, every add masked: an unmasked sum passes 2^53 under a float-backed
    // host in the second block and the digest diverges there. Streamed a block at a time, so a
    // large encoding is never held a second time as bytes.

    let private k: uint32[] =
        [| 0x428a2f98u
           0x71374491u
           0xb5c0fbcfu
           0xe9b5dba5u
           0x3956c25bu
           0x59f111f1u
           0x923f82a4u
           0xab1c5ed5u
           0xd807aa98u
           0x12835b01u
           0x243185beu
           0x550c7dc3u
           0x72be5d74u
           0x80deb1feu
           0x9bdc06a7u
           0xc19bf174u
           0xe49b69c1u
           0xefbe4786u
           0x0fc19dc6u
           0x240ca1ccu
           0x2de92c6fu
           0x4a7484aau
           0x5cb0a9dcu
           0x76f988dau
           0x983e5152u
           0xa831c66du
           0xb00327c8u
           0xbf597fc7u
           0xc6e00bf3u
           0xd5a79147u
           0x06ca6351u
           0x14292967u
           0x27b70a85u
           0x2e1b2138u
           0x4d2c6dfcu
           0x53380d13u
           0x650a7354u
           0x766a0abbu
           0x81c2c92eu
           0x92722c85u
           0xa2bfe8a1u
           0xa81a664bu
           0xc24b8b70u
           0xc76c51a3u
           0xd192e819u
           0xd6990624u
           0xf40e3585u
           0x106aa070u
           0x19a4c116u
           0x1e376c08u
           0x2748774cu
           0x34b0bcb5u
           0x391c0cb3u
           0x4ed8aa4au
           0x5b9cca4fu
           0x682e6ff3u
           0x748f82eeu
           0x78a5636fu
           0x84c87814u
           0x8cc70208u
           0x90befffau
           0xa4506cebu
           0xbef9a3f7u
           0xc67178f2u |]

    let private rotr (x: uint32) (n: int) : uint32 = (x >>> n) ||| (x <<< (32 - n))

    let inline private (.+.) (x: uint32) (y: uint32) : uint32 = (x + y) &&& 0xFFFFFFFFu

    let private hexChars = "0123456789abcdef"

#if FABLE_COMPILER
    /// The UTF-16 unit at `i`, as an int (Phase 358): `charCodeAt`, where Fable compiles `s[i]` to
    /// a one-character string first and reads its code from that.
    [<Fable.Core.Emit("$0.charCodeAt($1)")>]
    let private unitAt (s: string) (i: int) : int = Fable.Core.Util.jsNative
#else
    /// The UTF-16 unit at `i`, as an int.
    let inline private unitAt (s: string) (i: int) : int = int s[i]
#endif

    /// One compression of the 64 bytes of `buf` from `off` into the state `h`, through the
    /// schedule `w`. Every index is proved by the caller: `w` is 64 long, `h` 8, `k` 64, and
    /// `off + 64` is at most `buf.Length`, so the accessors are the unchecked `Raw.get` / `Raw.set`.
    let private compress (h: uint32[]) (w: uint32[]) (buf: byte[]) (off: int) : unit =
        for t in 0..15 do
            let o = off + t * 4

            Raw.set
                w
                t
                ((uint32 (Raw.get o buf) <<< 24)
                 ||| (uint32 (Raw.get (o + 1) buf) <<< 16)
                 ||| (uint32 (Raw.get (o + 2) buf) <<< 8)
                 ||| uint32 (Raw.get (o + 3) buf))

        for t in 16..63 do
            let x = Raw.get (t - 15) w
            let y = Raw.get (t - 2) w
            let s0 = (rotr x 7) ^^^ (rotr x 18) ^^^ (x >>> 3)
            let s1 = (rotr y 17) ^^^ (rotr y 19) ^^^ (y >>> 10)
            Raw.set w t (Raw.get (t - 16) w .+. s0 .+. Raw.get (t - 7) w .+. s1)

        let mutable a = Raw.get 0 h
        let mutable b = Raw.get 1 h
        let mutable c = Raw.get 2 h
        let mutable d = Raw.get 3 h
        let mutable e = Raw.get 4 h
        let mutable f = Raw.get 5 h
        let mutable g = Raw.get 6 h
        let mutable hh = Raw.get 7 h

        for t in 0..63 do
            let s1 = (rotr e 6) ^^^ (rotr e 11) ^^^ (rotr e 25)
            let ch = (e &&& f) ^^^ ((~~~e) &&& g)
            let temp1 = hh .+. s1 .+. ch .+. Raw.get t k .+. Raw.get t w
            let s0 = (rotr a 2) ^^^ (rotr a 13) ^^^ (rotr a 22)
            let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
            let temp2 = s0 .+. maj
            hh <- g
            g <- f
            f <- e
            e <- d .+. temp1
            d <- c
            c <- b
            b <- a
            a <- temp1 .+. temp2

        Raw.set h 0 (Raw.get 0 h .+. a)
        Raw.set h 1 (Raw.get 1 h .+. b)
        Raw.set h 2 (Raw.get 2 h .+. c)
        Raw.set h 3 (Raw.get 3 h .+. d)
        Raw.set h 4 (Raw.get 4 h .+. e)
        Raw.set h 5 (Raw.get 5 h .+. f)
        Raw.set h 6 (Raw.get 6 h .+. g)
        Raw.set h 7 (Raw.get 7 h .+. hh)

    /// The bytes the UTF-8 walk writes before it compresses the whole blocks among them.
    let private chunkBytes = 1 <<< 14

    /// Lowercase-hex SHA-256 over the UTF-8 bytes of `s`: the managed copy, which is the digest
    /// under Fable and which the suite holds to the substrate's on .NET as well.
    ///
    /// Phase 358: the UTF-8 walk writes a chunk of bytes into one byte buffer (a typed array under
    /// Fable), then compresses the chunk's whole blocks in one pass, so no closure is called per byte
    /// and no index goes through Fable's shared bounds-checked helper. The bytes hashed, and so the
    /// digest, are the ones the per-byte form hashed.
    let sha256HexPortable (s: string) : string =
        let h =
            [| 0x6a09e667u
               0xbb67ae85u
               0x3c6ef372u
               0xa54ff53au
               0x510e527fu
               0x9b05688cu
               0x1f83d9abu
               0x5be0cd19u |]

        let w = Array.zeroCreate<uint32> 64
        // A unit writes at most four bytes past the fill line, and the padding at most 72 more.
        let buf = Array.zeroCreate<byte> (chunkBytes + 128)
        let mutable fill = 0
        // The bytes compressed so far: whole blocks only.
        let mutable hashed = 0

        // Compress the whole blocks of `buf[0 .. fill - 1]` and carry the rest to the front.
        let flush () =
            let whole = fill - (fill % 64)
            let mutable off = 0

            while off < whole do
                compress h w buf off
                off <- off + 64

            for j in 0 .. fill - whole - 1 do
                Raw.set buf j (Raw.get (whole + j) buf)

            hashed <- hashed + whole
            fill <- fill - whole

        let n = s.Length
        let mutable i = 0

        while i < n do
            let c = unitAt s i

            if c < 0x80 then
                Raw.set buf fill (byte c)
                fill <- fill + 1
            elif c < 0x800 then
                Raw.set buf fill (byte (0xC0 ||| (c >>> 6)))
                Raw.set buf (fill + 1) (byte (0x80 ||| (c &&& 0x3F)))
                fill <- fill + 2
            elif
                c >= 0xD800
                && c <= 0xDBFF
                && i + 1 < n
                && (let lo = unitAt s (i + 1) in lo >= 0xDC00 && lo <= 0xDFFF)
            then
                let cp = 0x10000 + ((c - 0xD800) <<< 10) + (unitAt s (i + 1) - 0xDC00)
                Raw.set buf fill (byte (0xF0 ||| (cp >>> 18)))
                Raw.set buf (fill + 1) (byte (0x80 ||| ((cp >>> 12) &&& 0x3F)))
                Raw.set buf (fill + 2) (byte (0x80 ||| ((cp >>> 6) &&& 0x3F)))
                Raw.set buf (fill + 3) (byte (0x80 ||| (cp &&& 0x3F)))
                fill <- fill + 4
                i <- i + 1
            elif c >= 0xD800 && c <= 0xDFFF then
                Raw.set buf fill 0xEFuy
                Raw.set buf (fill + 1) 0xBFuy
                Raw.set buf (fill + 2) 0xBDuy
                fill <- fill + 3
            else
                Raw.set buf fill (byte (0xE0 ||| (c >>> 12)))
                Raw.set buf (fill + 1) (byte (0x80 ||| ((c >>> 6) &&& 0x3F)))
                Raw.set buf (fill + 2) (byte (0x80 ||| (c &&& 0x3F)))
                fill <- fill + 3

            if fill >= chunkBytes then
                flush ()

            i <- i + 1

        // Padding: 0x80, zeros to 56 mod 64, then the bit length as two big-endian `uint32` halves.
        let byteLen = hashed + fill
        Raw.set buf fill 0x80uy
        fill <- fill + 1

        while fill % 64 <> 56 do
            Raw.set buf fill 0uy
            fill <- fill + 1

        let lo = uint32 byteLen <<< 3
        let hi = uint32 byteLen >>> 29

        for j in 0..3 do
            Raw.set buf (fill + j) (byte ((hi >>> (24 - 8 * j)) &&& 0xFFu))
            Raw.set buf (fill + 4 + j) (byte ((lo >>> (24 - 8 * j)) &&& 0xFFu))

        fill <- fill + 8
        flush ()

        let hex = Array.zeroCreate<char> 64

        for j in 0..7 do
            let v = Raw.get j h

            for q in 0..7 do
                Raw.set hex (j * 8 + q) hexChars[int ((v >>> (28 - 4 * q)) &&& 0xFu)]

        System.String(hex)

    /// Lowercase-hex SHA-256 over the UTF-8 bytes of `s`, VALUE-IDENTICAL on every host. On .NET it
    /// is the platform's SHA-256 over the platform's UTF-8 encoder (Phase 357: the managed copy ran
    /// at about 30 ns a character there, a sixth of a decode); the encoder replaces an unpaired
    /// surrogate with U+FFFD exactly as the copy does, and is fed a chunk at a time so a large
    /// encoding is still never held a second time as bytes. Under Fable it is the copy above.
    let sha256Hex (s: string) : string =
#if FABLE_COMPILER
        sha256HexPortable s
#else
        use hash =
            System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256
            )

        let encoder = System.Text.UTF8Encoding(false).GetEncoder()
        let chunk = 1 <<< 16
        // Three bytes a unit at most, and four more for a surrogate the previous chunk held back.
        let bytes = Array.zeroCreate<byte> (chunk * 3 + 4)
        let mutable i = 0

        while i < s.Length do
            let len = min chunk (s.Length - i)

            let n =
                encoder.GetBytes(
                    System.MemoryExtensions.AsSpan(s, i, len),
                    System.Span<byte>(bytes),
                    (i + len = s.Length)
                )

            hash.AppendData(bytes, 0, n)
            i <- i + len

        System.Convert.ToHexStringLower(hash.GetHashAndReset())
#endif

    // ---- the exact cell and table encodings ----
    //
    // The column codec round-trips a table to a NORMAL FORM (an int in a float column comes back a
    // float, decimal text comes back canonical), which is right for a table on the wire and wrong
    // for a cache: a cached cell is reused in place of an evaluation, so it has to come back as
    // the cell that was computed. Every cell is therefore written under its own case: an int, a
    // bool and a string as the bare JSON value, the absent cell as `[]`, and the other four as a
    // one-member object naming the case. A float is finite JSON where it can be and a token where
    // it cannot (`NaN`, the infinities, and `-0`, which the canonical float layout folds into `0`).
    // `{}` is a slot that holds no cell at all: a row that never reached the step.

    let floatJson (f: float) : JVal =
        match JVal.nonFiniteToken f with
        | Some tok -> JStr tok
        | None -> if f = 0.0 && 1.0 / f < 0.0 then JStr "-0" else JFloat f

    let cellJson (c: Cell) : JVal =
        if isNull (box c) then
            JObj []
        else
            match c with
            | Null -> JArr []
            | Int i -> JInt i
            | Bool b -> JBool b
            | Str s -> JStr s
            | Float f -> JObj [ "f", floatJson f ]
            | Date s -> JObj [ "d", JStr s ]
            | Timestamp s -> JObj [ "t", JStr s ]
            | Decimal s -> JObj [ "m", JStr s ]
            // Phase 895: the canonical digits under their own key, a string as the column codec writes one.
            | Int64 v -> JObj [ "l", JStr(string v) ]

    /// Decode one cell. `unreached` says whether `{}` (no cell) is admitted here: it is in a step's
    /// cached cells and nowhere else.
    let cellOfJson (unreached: bool) (el: JVal) : Result<Cell, ColumnError> =
        match el with
        | JArr [] -> Ok Null
        | JInt i -> Ok(Int i)
        | JBool b -> Ok(Bool b)
        | JStr s -> Ok(Str s)
        | JObj [] when unreached -> Ok(Unchecked.defaultof<Cell>)
        | JObj [ "f", JFloat f ] -> Ok(Float f)
        | JObj [ "f", JInt i ] -> Ok(Float(float i))
        | JObj [ "f", JStr "NaN" ] -> Ok(Float nan)
        | JObj [ "f", JStr "Infinity" ] -> Ok(Float infinity)
        | JObj [ "f", JStr "-Infinity" ] -> Ok(Float(-infinity))
        | JObj [ "f", JStr "-0" ] -> Ok(Float(-0.0))
        | JObj [ "d", JStr s ] -> Ok(Date s)
        | JObj [ "t", JStr s ] -> Ok(Timestamp s)
        | JObj [ "m", JStr s ] -> Ok(Decimal s)
        | JObj [ "l", JStr s ] ->
            match Int64Text.tryParse s with
            | Some v -> Ok(Int64 v)
            | None -> Error(MalformedShape("incremental state: not a 64-bit integer (" + s + ")"))
        | _ -> Error(MalformedShape("incremental state: not a cell (" + JVal.kindName el + ")"))

    // ---- the packed runs (Phase 357) ----
    //
    // A state's large members are written as RUNS: one JSON string carrying many values, so that a
    // reader allocates one `JVal` per run rather than one per cell, and the substrate's parser reads
    // a run as one string. Still canonical text, and the same text on every host: ints in decimal,
    // floats in the canonical layout, strings with their length in UTF-16 units before them.
    //
    // - ints: `1,-2,3`, comma-separated, no leading zero, no `-0`.
    // - floats: the canonical layout of each, comma-separated, with the tokens `NaN`, `Infinity`,
    //   `-Infinity` and `-0` where the layout has none of its own.
    // - bools: one character each, `t` or `f`.
    // - strings: `<length>:<text>` each, back to back. The length counts UTF-16 units, which both
    //   hosts count alike. A string that is not well-formed UTF-16 stays visible to the guarded
    //   render: a length's digits or its colon stand between any two strings, so no lone surrogate
    //   is paired by its neighbour.
    //
    // A cell run (`runJson`) names the one case its cells hold — `ints`, `floats`, `bools`,
    // `strings`, `dates`, `timestamps`, `decimals`, or `nulls` where none is a value — with `n` the
    // slot count, `values` the packed values in order and, where any slot is not a value, `mask`:
    // one character a slot, `v` a value, `n` the absent cell, `u` a slot that holds no cell (a row
    // that never reached the step). A run whose cells are of more than one case (an int in a float
    // column) is written as `cells`: one JSON value per cell, the per-cell form below.

#if FABLE_COMPILER
    /// Append `i` in decimal to `sb`: `string i`, one piece (Phase 358). Fable's builder keeps every
    /// append as a piece and joins them once, so the digit-a-piece form below cost a piece per
    /// digit there, where here the engine writes the digits itself.
    let private appendInt (sb: System.Text.StringBuilder) (i: int) = sb.Append(string i) |> ignore
#else
    /// Append `i` in decimal to `sb`: the digits `string i` writes, without a string per value.
    let private appendInt (sb: System.Text.StringBuilder) (i: int) =
        // Worked in the negative range, which holds every int, `Int32.MinValue` included: `p` is
        // the largest power of ten not above the magnitude, then one digit per power, highest first.
        let mutable v = if i < 0 then i else -i

        if i < 0 then
            sb.Append('-') |> ignore

        let mutable p = 1

        while v / 10 <= -p do
            p <- p * 10

        while p > 0 do
            let d = -(v / p)
            sb.Append(char (int '0' + d)) |> ignore
            v <- v + d * p
            p <- p / 10
#endif

    let private refused (what: string) : Result<'a, ColumnError> =
        Error(MalformedShape("incremental state: " + what))

    /// A reader over one run's text: the position it has reached, and the first refusal.
    type private Cursor(text: string) =
        let mutable pos = 0
        member _.Text = text
        member _.Pos = pos
        member _.AtEnd = pos >= text.Length
        member _.Peek = text[pos]
        member _.Advance(n: int) = pos <- pos + n

    /// One int at the cursor, held to `-?(0|[1-9][0-9]*)` and the int range.
    let private readInt (c: Cursor) : int option =
        let text = c.Text
        let n = text.Length
        let mutable p = c.Pos
        let negative = p < n && text[p] = '-'

        if negative then
            p <- p + 1

        let first = p
        // Accumulated negatively, so `Int32.MinValue` is read without overflow.
        let mutable acc = 0
        let mutable ok = true

        while ok && p < n && text[p] >= '0' && text[p] <= '9' do
            let d = int text[p] - int '0'

            if acc < -214748364 || (acc = -214748364 && d > 8) then
                ok <- false
            else
                acc <- acc * 10 - d
                p <- p + 1

        let digits = p - first

        if
            not ok
            || digits = 0
            || (digits > 1 && text[first] = '0')
            || (negative && acc = 0)
            || (not negative && acc = System.Int32.MinValue)
        then
            None
        else
            c.Advance(p - c.Pos)
            Some(if negative then acc else -acc)

    /// The ints of an `ints` text, `count` of them (or as many as it holds, where `count` is -1).
    let private readInts (count: int) (text: string) : Result<int[], ColumnError> =
        let held =
            if text.Length = 0 then
                0
            else
                let mutable commas = 0

                for k in 0 .. text.Length - 1 do
                    if text[k] = ',' then
                        commas <- commas + 1

                commas + 1

        if count >= 0 && held <> count then
            refused ("a run holds " + string held + " ints where its count says " + string count)
        else
            let out = Array.zeroCreate<int> held
            let c = Cursor text
            let mutable failed = false
            let mutable k = 0

            while not failed && k < held do
                if k > 0 then
                    if not c.AtEnd && c.Peek = ',' then
                        c.Advance 1
                    else
                        failed <- true

                if not failed then
                    match readInt c with
                    // `k < held`, the array's length: the unchecked write (Phase 358).
                    | Some v -> Raw.set out k v
                    | None -> failed <- true

                k <- k + 1

            if failed || not c.AtEnd then
                refused "a run of ints is not ints separated by commas"
            else
                Ok out

    let intsText (xs: int[]) : string =
#if FABLE_COMPILER
        // Phase 358: the engine's own join over the typed array, which writes each int as `string`
        // writes it; one string, where the builder below holds a piece per value and per comma.
        System.String.Join(",", xs)
#else
        let sb = System.Text.StringBuilder()

        for k in 0 .. xs.Length - 1 do
            if k > 0 then
                sb.Append(',') |> ignore

            appendInt sb xs[k]

        sb.ToString()
#endif

    let intsOf (text: string) : Result<int[], ColumnError> = readInts -1 text

    /// A float's token in a run: the canonical layout, or the token the layout has none for.
    let private floatToken (f: float) : string =
        match JVal.nonFiniteToken f with
        | Some tok -> tok
        | None ->
            if f = 0.0 && 1.0 / f < 0.0 then
                "-0"
            else
                FloatLayout.canonical f

    let private floatOfToken (tok: string) : float option =
        match tok with
        | "NaN" -> Some nan
        | "Infinity" -> Some infinity
        | "-Infinity" -> Some(-infinity)
        | "-0" -> Some(-0.0)
        | _ when Json.isJsonNumber tok ->
            match
                System.Double.TryParse(
                    tok,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, v when not (System.Double.IsNaN v || System.Double.IsInfinity v) -> Some v
            | _ -> None
        | _ -> None

    let floatsText (xs: float[]) : string =
        let sb = System.Text.StringBuilder()

        for k in 0 .. xs.Length - 1 do
            if k > 0 then
                sb.Append(',') |> ignore

            sb.Append(floatToken xs[k]) |> ignore

        sb.ToString()

    /// The floats of a `floats` text, `count` of them.
    let private readFloats (count: int) (text: string) : Result<float[], ColumnError> =
        let toks = if text.Length = 0 then [||] else text.Split([| ',' |])

        if toks.Length <> count then
            refused (
                "a run holds "
                + string toks.Length
                + " floats where its count says "
                + string count
            )
        else
            let out = Array.zeroCreate<float> count
            let mutable failed = false
            let mutable k = 0

            while not failed && k < count do
                match floatOfToken toks[k] with
                | Some f -> out[k] <- f
                | None -> failed <- true

                k <- k + 1

            if failed then
                refused "a run of floats holds a token that is not a float"
            else
                Ok out

    let floatsOf (count: int) (text: string) : Result<float[], ColumnError> = readFloats count text

    let boolsText (xs: bool[]) : string =
        let chars = Array.zeroCreate<char> xs.Length

        for k in 0 .. xs.Length - 1 do
            chars[k] <- if xs[k] then 't' else 'f'

        System.String(chars)

    let boolsOf (text: string) : Result<bool[], ColumnError> =
        let out = Array.zeroCreate<bool> text.Length
        let mutable failed = false

        for k in 0 .. text.Length - 1 do
            match text[k] with
            | 't' -> out[k] <- true
            | 'f' -> out[k] <- false
            | _ -> failed <- true

        if failed then
            refused "a run of bools holds a character that is neither t nor f"
        else
            Ok out

    let private appendString (sb: System.Text.StringBuilder) (s: string) =
        appendInt sb s.Length
        sb.Append(':').Append(s) |> ignore

    /// The strings of a `strings` text, `count` of them, each with `prefix` before it.
    let private readStrings (prefix: string) (count: int) (text: string) : Result<string[], ColumnError> =
        let out = Array.zeroCreate<string> count
        let c = Cursor text
        let mutable failed = false
        let mutable k = 0

        while not failed && k < count do
            match readInt c with
            | Some len when len >= 0 && not c.AtEnd && c.Peek = ':' && c.Pos + 1 + len <= text.Length ->
                let s = text.Substring(c.Pos + 1, len)
                out[k] <- if prefix.Length = 0 then s else prefix + s
                c.Advance(1 + len)
            | _ -> failed <- true

            k <- k + 1

        if failed || not c.AtEnd then
            refused "a run of strings is not as many length-prefixed strings as its count says"
        else
            Ok out

    /// The longest prefix every string shares, never ending inside a surrogate pair.
    let private commonPrefix (xs: string[]) : string =
        if xs.Length = 0 then
            ""
        else
            let first = xs[0]
            let mutable len = first.Length

            for k in 1 .. xs.Length - 1 do
                let s = xs[k]
                let mutable j = 0

                while j < len && j < s.Length && s[j] = first[j] do
                    j <- j + 1

                len <- j

            if len > 0 && int first[len - 1] >= 0xD800 && int first[len - 1] <= 0xDBFF then
                len <- len - 1

            first.Substring(0, len)

    /// An array of strings (the row tokens, the group tokens): the prefix they all share written
    /// once, then each string's remainder.
    let stringsJson (xs: string[]) : JVal =
        let prefix = commonPrefix xs
        let sb = System.Text.StringBuilder()

        for s in xs do
            appendString sb (s.Substring prefix.Length)

        JObj [ "n", JInt xs.Length; "prefix", JStr prefix; "values", JStr(sb.ToString()) ]

    /// A member of a JSON object, or the refusal naming it.
    let private memberOf (name: string) (el: JVal) : Result<JVal, ColumnError> =
        match el with
        | JObj fields ->
            match fields |> List.tryFind (fun (n, _) -> n = name) with
            | Some(_, v) -> Ok v
            | None -> Error(MissingField name)
        | _ -> refused ("expected an object carrying '" + name + "'")

    let private textOf (name: string) (el: JVal) : Result<string, ColumnError> =
        match memberOf name el with
        | Ok(JStr s) -> Ok s
        | Ok _ -> refused ("'" + name + "' is not a string")
        | Error e -> Error e

    let private countOf (el: JVal) : Result<int, ColumnError> =
        match memberOf "n" el with
        | Ok(JInt n) when n >= 0 -> Ok n
        | Ok _ -> refused "a run's count is not a count"
        | Error e -> Error e

    let stringsOf (el: JVal) : Result<string[], ColumnError> =
        countOf el
        |> Result.bind (fun n ->
            textOf "prefix" el
            |> Result.bind (fun prefix -> textOf "values" el |> Result.bind (readStrings prefix n)))

    /// The case a cell is under, as the run tag that holds it; `nulls` for the absent cell.
    let private caseTag (c: Cell) : string =
        match c with
        | Null -> "nulls"
        | Int _ -> "ints"
        | Float _ -> "floats"
        | Bool _ -> "bools"
        | Str _ -> "strings"
        | Date _ -> "dates"
        | Timestamp _ -> "timestamps"
        | Decimal _ -> "decimals"
        // Phase 895: no packed run carries a 64-bit integer; a run holding one is written as `cells`.
        | Int64 _ -> "cells"

    let private runTags =
        [ "ints"
          "floats"
          "bools"
          "strings"
          "dates"
          "timestamps"
          "decimals"
          "nulls"
          "cells" ]

    /// A run of cells. `{}`-free: a null reference in `xs` is a slot that holds no cell.
    let runJson (xs: Cell[]) : JVal =
        let mutable tag = "nulls"
        let mutable mixed = false
        let mutable masked = false

        for c in xs do
            if isNull (box c) then
                masked <- true
            else
                match c with
                | Null -> masked <- true
                | _ ->
                    let t = caseTag c

                    if t = "cells" then
                        mixed <- true
                    elif tag = "nulls" then
                        tag <- t
                    elif tag <> t then
                        mixed <- true

        if mixed then
            Canonical.typed "cells" [ "values", JArr(xs |> Array.map cellJson |> List.ofArray) ]
        else
            let sb = System.Text.StringBuilder()
            let mutable first = true

            for c in xs do
                if not (isNull (box c)) then
                    match c with
                    | Null -> ()
                    | Int i ->
                        if not first then
                            sb.Append(',') |> ignore

                        appendInt sb i
                        first <- false
                    | Float f ->
                        if not first then
                            sb.Append(',') |> ignore

                        sb.Append(floatToken f) |> ignore
                        first <- false
                    | Bool b -> sb.Append(if b then 't' else 'f') |> ignore
                    | Str s
                    | Date s
                    | Timestamp s
                    | Decimal s -> appendString sb s
                    // A run holding a 64-bit integer is `mixed`, written as `cells` above.
                    | Int64 _ -> invalidOp "a packed run never holds a 64-bit integer"

            let mask =
                if masked then
                    let chars = Array.zeroCreate<char> xs.Length

                    for k in 0 .. xs.Length - 1 do
                        let c = xs[k]

                        chars[k] <-
                            if isNull (box c) then
                                'u'
                            else
                                match c with
                                | Null -> 'n'
                                | _ -> 'v'

                    [ "mask", JStr(System.String(chars)) ]
                else
                    []

            Canonical.typed tag ([ "n", JInt xs.Length; "values", JStr(sb.ToString()) ] @ mask)

    /// Read a run of cells. `unreached` says whether a slot that holds no cell is admitted here: it
    /// is in a step's cached cells and a window's cell run, and nowhere else.
    let runOf (unreached: bool) (el: JVal) : Result<Cell[], ColumnError> =
        match memberOf "$type" el with
        | Error e -> Error e
        | Ok(JStr "cells") ->
            match memberOf "values" el with
            | Ok(JArr xs) ->
                let out = Array.zeroCreate<Cell> (List.length xs)
                let mutable failed = None
                let mutable rest = xs
                let mutable k = 0

                while failed.IsNone && not (List.isEmpty rest) do
                    match cellOfJson unreached (List.head rest) with
                    | Ok c -> out[k] <- c
                    | Error e -> failed <- Some e

                    rest <- List.tail rest
                    k <- k + 1

                match failed with
                | Some e -> Error e
                | None -> Ok out
            | Ok _ -> refused "a run of cells holds its values as an array"
            | Error e -> Error e
        | Ok(JStr tag) when List.contains tag runTags ->
            match countOf el, textOf "values" el with
            | Error e, _
            | _, Error e -> Error e
            | Ok n, Ok text ->
                // Which slots hold a value, and how many.
                let maskResult =
                    match memberOf "mask" el with
                    | Error(MissingField _) -> Ok None
                    | Error e -> Error e
                    | Ok(JStr m) ->
                        if m.Length <> n then
                            refused "a run's mask is not one character a slot"
                        else
                            let mutable ok = true

                            for k in 0 .. m.Length - 1 do
                                match m[k] with
                                | 'v'
                                | 'n' -> ()
                                | 'u' when unreached -> ()
                                | _ -> ok <- false

                            if ok then
                                Ok(Some m)
                            else
                                refused "a run's mask holds a slot this member does not admit"
                    | Ok _ -> refused "a run's mask is not a string"

                match maskResult with
                | Error e -> Error e
                | Ok mask ->
                    let values =
                        match mask with
                        | None -> n
                        | Some m ->
                            let mutable v = 0

                            for k in 0 .. m.Length - 1 do
                                if m[k] = 'v' then
                                    v <- v + 1

                            v

                    let decoded: Result<Cell[], ColumnError> =
                        match tag with
                        | "ints" -> readInts values text |> Result.map (Array.map Int)
                        | "floats" -> readFloats values text |> Result.map (Array.map Float)
                        | "bools" ->
                            if text.Length <> values then
                                refused "a run of bools is not one character a value"
                            else
                                boolsOf text |> Result.map (Array.map Bool)
                        | "strings" -> readStrings "" values text |> Result.map (Array.map Str)
                        | "dates" -> readStrings "" values text |> Result.map (Array.map Date)
                        | "timestamps" -> readStrings "" values text |> Result.map (Array.map Timestamp)
                        | "decimals" -> readStrings "" values text |> Result.map (Array.map Decimal)
                        | _ ->
                            if values = 0 && text.Length = 0 then
                                Ok [||]
                            else
                                refused "a run of absent cells holds a value"

                    match decoded, mask with
                    | Error e, _ -> Error e
                    | Ok cells, None -> Ok cells
                    | Ok cells, Some m ->
                        let out = Array.zeroCreate<Cell> n
                        let mutable v = 0

                        for k in 0 .. n - 1 do
                            match m[k] with
                            | 'v' ->
                                out[k] <- cells[v]
                                v <- v + 1
                            | 'n' -> out[k] <- Null
                            | _ -> ()

                        Ok out
        | Ok(JStr tag) -> Error(WireRefusal.unknownTag (tag, runTags))
        | Ok _ -> refused "a run's tag is not a string"

    /// Rows of cells (a group's key and aggregate cells, a relation's key cells): each row's length
    /// (`-1` for a row the state holds no array for), then one run per position, holding that
    /// position's cell of every row long enough to have one. Column by column, because a position
    /// holds one case down the rows where a row holds several across them.
    let matrixJson (rows: Cell[][]) : JVal =
        let lengths = rows |> Array.map (fun r -> if isNull (box r) then -1 else r.Length)

        let width = if lengths.Length = 0 then 0 else Array.max lengths

        JObj
            [ "lengths", JStr(intsText lengths)
              "columns",
              JArr(
                  [ for j in 0 .. width - 1 ->
                        runJson (
                            rows
                            |> Array.choose (fun r -> if isNull (box r) || r.Length <= j then None else Some r[j])
                        ) ]
              ) ]

    let matrixOf (el: JVal) : Result<Cell[][], ColumnError> =
        match textOf "lengths" el |> Result.bind intsOf, memberOf "columns" el with
        | Error e, _
        | _, Error e -> Error e
        | Ok _, Ok(JObj _ | JStr _ | JInt _ | JFloat _ | JBool _) -> refused "a matrix's columns are not an array"
        | Ok lengths, Ok cols ->
            let columns =
                match cols with
                | JArr xs -> xs
                | _ -> []

            let width = if lengths.Length = 0 then 0 else Array.max lengths

            if lengths |> Array.exists (fun l -> l < -1) then
                refused "a matrix row's length is not a length"
            elif List.length columns <> width then
                refused "a matrix holds a run for each position up to its widest row"
            else
                let rows =
                    lengths
                    |> Array.map (fun l ->
                        if l < 0 then
                            Unchecked.defaultof<Cell[]>
                        else
                            Array.zeroCreate<Cell> l)

                let mutable failed = None
                let mutable j = 0

                for col in columns do
                    if failed.IsNone then
                        match runOf false col with
                        | Error e -> failed <- Some e
                        | Ok cells ->
                            let mutable v = 0

                            for r in rows do
                                if not (isNull (box r)) && r.Length > j then
                                    if v < cells.Length then
                                        r[j] <- cells[v]

                                    v <- v + 1

                            if v <> cells.Length then
                                failed <-
                                    Some(
                                        MalformedShape
                                            "incremental state: a matrix column holds another count of cells than its rows have positions"
                                    )

                    j <- j + 1

                match failed with
                | Some e -> Error e
                | None -> Ok rows

    /// A table exactly as it is held: the schema, then the columns in the table's own order, each
    /// with its own name, type and cells as a run. Nothing is matched to the schema or padded, so a
    /// table the evaluator reads through its total padding rule comes back the same table.
    /// A schema entry is `[name, type]` as it always was, and Core's field document
    /// (`ColumnCodec.fieldJson`: `{name, type, unit?, label?, …}`) where the field states metadata
    /// (Phase 429) — so a state over unitless columns is the bytes it was, and a field's unit,
    /// label and description survive a refresh that crosses the wire.
    let schemaJson (schema: Schema) : JVal =
        JArr(
            schema
            |> List.map (fun f ->
                if Field.hasMetadata f then
                    ColumnCodec.fieldJson f
                else
                    JArr [ JStr f.Name; JStr(ColumnType.tag f.Type) ])
        )

    let tableJson (t: Table) : JVal =
        JObj
            [ "schema", schemaJson t.Schema
              "columns",
              JArr(
                  t.Columns
                  |> List.map (fun c ->
                      JObj
                          [ "name", JStr c.Name
                            "type", JStr(ColumnType.tag c.Type)
                            "cells", runJson (Array.ofList (Column.toCells c)) ])
              ) ]

    /// The canonical hash of a pipeline: SHA-256 of its canonical wire string.
    let pipelineHash (pipeline: Transform list) : string =
        sha256Hex (DataFrameCodec.encodePipeline pipeline)

    /// The canonical text of a table's exact encoding, or the refusal of a string it holds that is
    /// not well-formed UTF-16.
    let tableText (t: Table) : Result<string, ColumnError> =
        match Canonical.tryWrite Rendering.CrossHost (tableJson t) with
        | Ok text -> Ok text
        | Error m -> Error(Malformed("incremental state: source: " + m))

    /// The fingerprint of a source: SHA-256 of its exact canonical encoding. Two tables share one
    /// exactly when they hold the same schema, the same columns in the same order and the same
    /// cells under the same cases.
    let sourceFingerprint (t: Table) : string =
        sha256Hex (Canonical.write Rendering.CrossHost (tableJson t))
