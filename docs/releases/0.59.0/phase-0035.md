### A filter no longer hides a refusal written before it (Phase 35, D35.1) — BREAKING, `behaviour`

**This changes existing answers.** A pipeline is refused where a step casts a string that is no date or timestamp, also
where a later filter drops the row that holds it. Before, `evalPipeline` moved the filter ahead of the cast, so the row
was gone before the cast met it, and the pipeline answered. `evalPipelineAsWritten` always refused it. The two now agree.

| Column `text` | Pipeline | Before | Now |
|---|---|---|---|
| `2024-05-06`, `unknown` | cast `text` to `date`, then keep `text <> "unknown"` | one row | refused |
| `2024-05-06`, `unknown` | keep `text <> "unknown"`, then cast `text` to `date` | one row | the same |
| `2024-05-06`, `2024-05-07` | cast `text` to `date`, then any filter | answered | the same |

**Which pipelines are refused now.** All of these hold:

- a `derive` casts a string to `date`, `timestamp`, `timestamp_ms`, `timestamp_us` or `timestamp_ns`, bare or inside
  another expression (under `isNull`, in a `coalesce`);
- a later filter does not read the derived column, and only sorts and derives stand between the two;
- the filter drops every row whose text the cast refuses.

The same holds of a `derive` that takes the `least` or `greatest` of an int, a decimal and a float, in one call with the
int before the other two. A decimal does not compare with a float, so such a call can be refused.

**A refusal can name another row.** Where a pipeline was refused before and is refused now, the message now names the row
the pipeline as written meets first. That also goes for a filter that makes such a cast and stands after a sort.

**Unchanged.** Every pipeline on which `evalPipeline` and `evalPipelineAsWritten` agreed. A filter still moves ahead of a
cast that cannot fail: to a string, of a null, of a timestamp to a date, or to the same or a finer unit.

**The class.** No public signature or wire byte moves, and `api/` is unchanged. What a consumer can observe is a refusal
of a pipeline that was answered: a `behaviour` change. `0.58.0` is tagged, so the slot opens at `0.59.0`.
`transform-laws.json` moves in its version stamp only.

**What a consumer does.**

- *Write the filter first*, and the cast after it. The rows it drops are then never cast. In the F# algebra:

  ```fsharp
  [ Filter(Binary(Ne, Col "text", Lit(Str "unknown")))
    Derive("day", Cast(DateType, Col "text")) ]
  ```

- *Where the filter cannot come first*, guard the cast. A `case` evaluates only the branch it takes:

  ```fsharp
  Derive("day", Case([ Binary(Eq, Col "text", Lit(Str "unknown")), Lit Null ], Cast(DateType, Col "text")))
  ```

- *For `least` and `greatest`*, write the filter first, or cast the decimal to a float in the call.
