# etch documentation

New to etch? Read the [README](../README.md) first, then [INSTALL.md](INSTALL.md).

## Getting started

- [INSTALL.md](INSTALL.md): the Windows installer or the wheel and plugin zip, upgrades, unattended installs,
  removal.
- [STANDALONE.md](STANDALONE.md): configuration and remote setup (etch on another machine than Altium).
- [CLIENTS-AND-MCP.md](CLIENTS-AND-MCP.md): the MCP server, agent clients, access modes and the agent skills.
- [COMPATIBILITY.md](COMPATIBILITY.md): the Altium versions etch is tested with, and what happens on a newer one.

## Daily use

- [CLI-REFERENCE.md](CLI-REFERENCE.md): every command and flag, staging rules and examples.
- [ERROR-CODES.md](ERROR-CODES.md): which error codes are retryable and the call that usually follows each.
- [ETCH-PANEL.md](ETCH-PANEL.md): the etch panel in Altium: status, access log and the pause switch.
- [IN-ALTIUM-SYNC.md](IN-ALTIUM-SYNC.md): export on save and Sync to etch.
- [MCAD-EXCHANGE.md](MCAD-EXCHANGE.md): the enclosure round trip (board STEP out, outline and holes in).
- [REUSABLE-BLOCKS.md](REUSABLE-BLOCKS.md): reusable schematic blocks and PCB rooms.

## Library work

- [LIBRARY-GUIDE.md](LIBRARY-GUIDE.md): one part end to end, from datasheet to footprint, symbol and 3D model.
- [MODEL-ALIGNMENT.md](MODEL-ALIGNMENT.md): placing a vendor STEP model on its footprint with `etch model`.
- [MODEL-ALIGNMENT-LOOP.md](MODEL-ALIGNMENT-LOOP.md): the placer and verifier protocol agents follow for it.
- [DESIRED-STATE.md](DESIRED-STATE.md): how etch plans and applies a library or schematic to a desired state.

## PCB

- [PCB-AUTOMATION.md](PCB-AUTOMATION.md): the PCB subsystem and its safety contract.
- [SHEET-DRAWING-PLAN-SPEC.md](SHEET-DRAWING-PLAN-SPEC.md): the sheet drawing plan format that `etch sheets`
  applies (schema: [sheet-drawing-plan.schema.json](sheet-drawing-plan.schema.json)).

## Reference

- [ARCHITECTURE.md](ARCHITECTURE.md): how the client, the plugin and Altium fit together, and the invariants.
- [MANAGED-API.md](MANAGED-API.md): the plugin's HTTP routes and every action in detail.
- [CAPABILITY-MATRIX.md](CAPABILITY-MATRIX.md): every action with its maturity, generated from the plugin;
  marks the release-only actions.
- [PRODUCTION-WORKFLOWS.md](PRODUCTION-WORKFLOWS.md): which capabilities are production-supported and their
  limits.
- [FORMATS.md](FORMATS.md): which file formats are public, and the units and names they share.
- [LIBRARY-IR.md](LIBRARY-IR.md): every field of the library bundle `etch pull` writes and `etch apply` reads,
  plus the generator IR. [ECAD-IR.md](ECAD-IR.md): the footprint IR.
- [RELIABILITY.md](RELIABILITY.md): how etch treats Altium as a fallible system (retries, timeouts, transactions, deployment).
- [VALIDATION.md](VALIDATION.md): what has been validated and how.
- [PROFILING.md](PROFILING.md): recording where a job's time goes (`--profile`, `etch profile`), the spans and how
  to read a trace.

## Security and privacy

- [SECURITY.md](../SECURITY.md): threat model, protections, verifying a release, reporting a vulnerability.
- [PRIVACY-AND-LOGS.md](PRIVACY-AND-LOGS.md): what etch sends, stores and logs, and where.

## Contributing

- [CONTRIBUTING.md](../CONTRIBUTING.md): how to report bugs, propose changes and send pull requests.
- [BUILDING.md](../BUILDING.md): building the client, the .NET tools and the plugin.
- [RELEASING.md](RELEASING.md): how a release is built and attested (maintainers).
- [ALTIUM-UPDATES.md](ALTIUM-UPDATES.md): what to check and change when a new Altium version comes out
  (maintainers).
- [CHANGELOG.md](../CHANGELOG.md): what changed in each version.
