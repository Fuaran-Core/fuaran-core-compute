### Text reads as a number alike in the JavaScript build and on .NET, and text that ends in U+0000 is refused (Phase 30, D30.1) — BREAKING, `behaviour`

**What changed on .NET.** One answer: text that ends in one or more U+0000 characters is refused `TypeError` by a cast
to int, by a cast to float and in the slice `datePart` takes. Before, the number in front of them was read: `5`
followed by U+0000 answered `5`. Every other text answers, or is refused, as before.

**What changed in the JavaScript build.** The evaluator compiled with Fable read text by the rules of the parsers that
build carries. It now answers what .NET answers.

- **To int, to float and in a `datePart` slice**, these are refused `TypeError` where a number was read: an underscore
  (`1_000`, `1_`), a hexadecimal, binary or octal form (`0x10`, `0b11`, `0o17`), and a no-break space, any other space
  outside ASCII, or a byte order mark beside the digits.
- **To float**, `NaN` and `Infinity` are answered in any case and with either sign: `nan`, `-NaN` and `infinity` were
  refused.

**What is read, on both.** To int, and in a slice: an optional `-` or `+` and ASCII digits, inside int32. To float: an
optional sign, ASCII digits with an optional point (`.5` and `5.` are read), and an optional exponent; a value past the
range is an infinity and one below it is zero. Spaces and U+0009 to U+000D may stand around either.

**The vectors.** `conformance/laws/dataframe-parity.json` gains 23 vectors, appended after every earlier one, which is
byte-identical. Six are answered text to float (`derive-cast-string-float-decimal`, `-white-space`, `-nearest`,
`-infinity`, `-negative-infinity`, `-nan`), 15 are refused text to float and two are refused text to int, each refusal
in a vector of its own. `transform-laws.json` moves in its version stamp only. The suite now runs every
pipeline of both files in the JavaScript build and holds each verdict, table and refusal class to .NET's.

**The class.** No public signature, wire byte or refusal text moves, and `api/` is unchanged. What a consumer can
observe is a refusal of text that was accepted: a `behaviour` change, the class of Phases 412, 441, 450 and 468.
`0.55.2` is tagged, so the slot advanced to `0.56.0`.

**What a consumer does.** Strip U+0000 from the end of a text before the cast, where the source pads with it. A consumer
of the JavaScript build that relied on `1_000` or `0x10` being read rewrites the text first. A host certifying against
`dataframe-parity.json` reproduces the 23 new vectors.
