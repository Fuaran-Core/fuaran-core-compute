### Each package carries its XML documentation, its symbols and its README, and the build refuses two more silent pattern faults (Phase 795, D795.1) — `none`, `packaging`

**What changed.**

- **Documentation.** Every `Fuaran.Compute.*` package ships `lib/net10.0/<package>.xml`, so an editor shows the doc
  comments of a package restored from the registry.
- **Symbols and source.** Each package is packed with a `.snupkg` beside it and SourceLink metadata (the repository
  URL and commit, untracked sources embedded). A CI build normalises embedded source paths; a local build does not.
- **The package.** The README travels inside each package, with package tags. The `fable/` source copy is packed
  under a forward-slash path.
- **The build.** FS0049 (an uppercase pattern identifier that binds a variable) and FS0026 (a rule that never
  matches) are errors beside FS0025. No source in this repository raised either.
- **One expression.** The Tweedie arm of `fitStatUnits` tests an integer power with F#'s `floor` rather than
  `System.Math.Floor`; the answer is the same on every input.

**What a consumer does.** Nothing. No public member, wire byte or answer moves.
