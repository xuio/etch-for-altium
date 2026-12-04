# NodeMCU automation fixture

This directory contains an unmodified, pinned copy of the compact NodeMCU
development-kit Altium project used by production-hardening and memory-soak
tests. It has one schematic, one PCB, and no external project-library
dependency, making it suitable for an isolated VM while still exercising a
real routed board.

- Upstream: https://github.com/nodemcu/nodemcu-devkit
- Commit: `b0f19d6d1c49b6db4aef56ddba789a7f92f6ecce`
- License: MIT; see `LICENSE.upstream`
- Retrieved: 2026-08-16

Pinned file SHA-256 values:

| File | SHA-256 |
| --- | --- |
| `NODEMCU_ESP12.PrjPCB` | `933e4c4cca539041148132a8d02ee6901b4c0c7e0d2093c6082161705737e957` |
| `NODEMCU_ESP12.SchDoc` | `cd415e8afcc7b47f2a0d7acf1e3a41d2304c4c4f02a70744d710ce24ba09707d` |
| `NODEMCU_ESP12.PcbDoc` | `5060fb6f0e80af09c8d5af376038a4e55044b28ae1d4dfa6a1fa354a6ea1e2f2` |

Canaries always copy these files into an allowlisted disposable directory.
They never save back into the vendored fixture.
