# Native checks (run on any machine, no host needed)

These pin behaviour of `Etch.ProviderData` that persisted data depends on.
`tests/test_native_smokes.py` runs the three smokes with the Python suite (skipped without the
.NET SDK); run `CanonicalHashGolden` by hand after touching ProviderData:

```bash
cd native/managed-plugin/tests   # from the etch checkout root
DOTNET_ROLL_FORWARD=Major dotnet run --project CanonicalHashGolden -c Release -- verify
DOTNET_ROLL_FORWARD=Major dotnet run --project RenderedObjectBoundsSmoke
DOTNET_ROLL_FORWARD=Major dotnet run --project NativeRenderPixelComparisonSmoke
DOTNET_ROLL_FORWARD=Major dotnet run --project ManagedDocumentSyncContractSmoke
```

(`DOTNET_ROLL_FORWARD=Major` lets the net8.0 projects run on a newer local .NET.)

| Check | Pins |
|---|---|
| `CanonicalHashGolden` | `ProviderDocuments.Hash` output for every tracked fixture JSON document (`fixtures/**/*.json`, plus any pathspecs in an optional `golden.extra-inputs`) and each nested object/array; `golden.tsv` was recorded with the original writer, from before its rewrite. Keys are relative to the etch tree, so it works in the etch repo, vendored (e.g. `vendor/etch`) and in a plain export; only a tree without fixtures skips (exit 0), while a missing `golden.tsv` or a golden that matches no input fails. A changed hash invalidates every stored bundle, plan, state, receipt and render cache key. `-- record` only after an intended, reviewed change. |
| `RenderedObjectBoundsSmoke` | Render framing: `RenderedObjectBounds` equals the original flood fill (kept in the test as the oracle). Pass a directory from `png_to_bgrx.py` to compare real captures too. |
| `NativeRenderPixelComparisonSmoke` | The cold-render pixel comparison policy (antialias tolerance vs real changes). |
| `ManagedDocumentSyncContractSmoke` | The document sync contract. |
