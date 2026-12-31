### The decimal casts are held at both ends of the 64-bit range (Phase 826, D826.1)

**No pipeline's answer changes.** The evaluator's internal reading of a decimal's integer part answered nothing for the least
`int64`, `-9223372036854775808`. Its one caller, the cast to `int`, refuses that value either way, and the cast to `int64`
read it correctly by a second route. There is now one reading, right at both ends, and both casts use it.

**The transform laws** gain four vectors, appended after every earlier one, which is unchanged:

| Vector | Cast | Answer |
|---|---|---|
| `int64-cast-decimal-ends` | `-9223372036854775808`, `9223372036854775807`, and each followed by `.9`, to `int64` | the value, truncated toward zero |
| `int64-cast-decimal-below-overflow-refused` | `-9223372036854775809` to `int64` | `OverflowError` |
| `int64-cast-decimal-above-overflow-refused` | `9223372036854775808` to `int64` | `OverflowError` |
| `int64-cast-decimal-int-overflow-refused` | `-9223372036854775808` to `int` | `OverflowError` |

**The class.** Patch: no public signature, wire byte or answer moves. It rides the open `0.60.0` slot.

**What a consumer does.** Nothing. A host certified against `transform-laws.json` evaluates the four new vectors, or skips
the `int64-` shapes if it has no 64-bit integer.
