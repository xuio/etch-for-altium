# Contributing to etch

Thanks for helping. Bug reports, fixes, docs and new actions are all welcome.

## Before you start

- **Questions and ideas:** use GitHub Discussions.
- **Bugs:** open an issue with the bug template: etch version, release or source plugin, local or remote
  mode, the command you ran and its output, and `etch doctor` output with secrets redacted. Remove
  anything from your designs you do not want public.
- **Security problems:** do not open an issue; see [SECURITY.md](SECURITY.md).
- **Larger changes** (a new action family, a format change): open an issue first so we can agree on the
  shape before you build it.

## Development setup

See [BUILDING.md](BUILDING.md). The Python client and the .NET provider-data pieces build on any OS; the
plugin itself needs Windows with Altium Designer. There is no public CI, so run the checks yourself:

```sh
pip install -e ".[test]"   # or: uv pip install -e ".[test]" (the client plus pytest and PyYAML)
ETCH_STANDALONE=1 python -m pytest -q tests
ruff check          # lint (config in pyproject.toml); no install needed with `uvx ruff check`
```

and, for plugin changes, a plugin build with zero warnings plus `etch selftest` on your Altium host. Say in
the pull request which Altium version you tested against and what you ran (supported versions:
[docs/COMPATIBILITY.md](docs/COMPATIBILITY.md)).

## How etch is built (the rules that matter in review)

- **Altium is the authority.** Read and write through Altium's own APIs, renders and output generators.
  Do not parse or write Altium binary files yourself, and do not reimplement Altium semantics (ERC, DRC,
  netlists) in etch.
- **Writes are hash-bound and verified.** A mutating action states the file hash it planned against,
  saves through Altium and reads the result back. Fail closed: when in doubt, stop with an error code and
  a hint, never guess.
- **Use the public Altium SDK.** No reflection into non-public Altium types. `native-source-rules.json`
  and the banned-API analyzer (`BannedSymbols.txt`) encode lessons learned; a rule failing is a review
  conversation, not something to suppress.
- **Altium enums by name.** Write `AltiumEnum.Value<PCB.TObjectId>("eTrackObject")` (a string literal), never
  `PCB.TObjectId.eTrackObject`: the build fails on a baked Altium enum value (ETCH001/ETCH002, see BUILDING.md).
- **Keep the daily surface small.** New verbs should fit the existing CLI/MCP shape (`etch <verb>`,
  compact JSON with an `exit_code`).
- **New actions, verbs and MCP tools need a capability declaration** (effect and a role per parameter);
  see "How the checks are declared" in [docs/CLIENTS-AND-MCP.md](docs/CLIENTS-AND-MCP.md).
- **Vocabulary:** the Windows PC that runs Altium is the *host*; the machine running `etch` is the
  *client*.

## Pull requests

- One logical change per pull request, with tests. Python tests live in `tests/`; contract tests for the
  .NET pieces in `native/managed-plugin/tests/`.
- If you add or change an action, regenerate `generated/` and the capability matrix
  (`python scripts/generate_api_surface.py`, `python scripts/generate_capability_docs.py` and
  `PYTHONPATH=src python scripts/generate_action_schemas.py`; all take `--check`). The action schemas read the
  params from the handler source and the results from the recorded replies (`scripts/generate_reply_schemas.py`'s
  reader), not from `generated/action-params.json` or `generated/reply-schemas.json`; `scripts/param_drift.py`,
  the capability matrix and the upgrade-gate fixture read the sources too. No generator reads another one's
  output, so one run of each is final in any order.
- Update the docs that describe the behaviour you changed, and add a line to [CHANGELOG.md](CHANGELOG.md).
- Test fixtures must be synthetic or tiny extracts you have the right to publish. Never commit customer
  designs, vendor libraries under restrictive licences, or Altium's own files.
- Contributions are accepted under the repository's licence ([LICENSE](LICENSE)).

## Conduct

Be kind and assume good intent. Critique code and ideas, never people. No harassment, insults or
discrimination of any kind, in issues, discussions, pull requests or anywhere else in the project.
Maintainers may edit or remove content and block participants who do not follow this. Report conduct
problems privately to a maintainer.
