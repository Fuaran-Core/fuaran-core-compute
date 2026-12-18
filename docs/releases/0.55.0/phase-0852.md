### Two visual downsampling steps, `Lttb` and `EnvelopeBin` (Phase 852, D852.1) — `Transform` and `EvalError` each gain a case

**What changed.**

- **`Transform.Lttb`** (`LttbSpec`: `X`, `Y`, `Threshold`, `Withheld`) reduces an ordered series to about
  `Threshold` of its rows by largest-triangle-three-buckets. **`Transform.EnvelopeBin`** (`EnvelopeBinSpec`: `X`,
  `Y`, `Buckets`, `Withheld`) keeps the first, least, greatest and last row of each of `Buckets` equal spans of the
  ordering. Each keeps whole input rows in input order and computes no cell. A row with a null ordering or value is a
  gap, a row whose named bool column is `true` is withheld; both are kept and split the series, and no reduction
  spans them. Every tie goes to the earliest row. `LttbSpec.create` and `EnvelopeBinSpec.create` author them.
- **The wire** gains `{"$type":"lttb",...}` and `{"$type":"envelopeBin",...}`; the count is an integer slot. Every
  earlier pipeline's canonical bytes are unchanged.
- **`EvalError.DownsampleError`** names a threshold below three, a bucket count below one, an ordering that
  decreases and a non-finite ordering or value, the last two by row.
- **Method cards** `compute.transform.lttb` and `compute.transform.envelopeBin`, with their refusals swept.
- **The transform laws** gain fifteen `lttb-` and `envelope-` vectors, appended after every earlier one, which is
  byte-identical; the node leg holds them, and a drawn 5000-row series, equal to .NET's under Fable.

**Class.** Breaking (`union-widening`): a consumer that matches `Transform` or `EvalError` exhaustively gains an
arm for each case. The version stays in the open `0.55.0` slot.

**What a consumer does.** A consumer that matches either union exhaustively adds the arms. A consumer certifying a
host against `transform-laws.json` reads the two step tags and `DownsampleError`, or skips the `lttb-` and
`envelope-` shapes, before it certifies against this release.
