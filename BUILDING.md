# Building etch

The Python client builds and tests anywhere. The Altium plugin needs **a Windows machine with Altium
Designer installed**: it compiles against the Altium assemblies in Altium's `System` folder, which are
not redistributable and not in this repository. There is no public CI; plugin builds are checked by hand
on a machine with Altium.

## Python client (any OS)

Python 3.11 or newer.

```sh
git clone <this repository> etch && cd etch
python -m venv .venv && . .venv/bin/activate          # Windows: .venv\Scripts\activate
pip install -e .                                       # gives `etch` and `etch-mcp` (+ Pillow, resvg-py)
pip install pytest pillow pyyaml jsonschema            # test-only packages
ETCH_STANDALONE=1 python -m pytest -q tests            # Windows PowerShell: $env:ETCH_STANDALONE=1; python -m pytest -q tests
```

Tests that need a live Altium host or files outside this repository skip with a reason.

**Release wheel.** The release workflow (`.github/workflows/release.yml`, docs/RELEASING.md) builds it from
the tagged commit of this repository. Build one by hand (`uv build` or `python -m build`) only from a clean
clone, never from a larger checkout: the wheel and sdist take LICENSE, package data and tests from the tree
they are built in. `tests/test_etch_resources.py` builds both and checks that the wheel is complete.
The release publishes the wheel only; the sdist is not a release asset.

`etch setup --from-source`, `etch dev` and `etch upgrade check` need this source checkout; an installed wheel
refuses them with a pointer here.

## .NET pieces that do not need Altium (any OS)

The provider-data library, its CLI and the contract tests target `net8.0` and build with the .NET 8 SDK:

```sh
dotnet build native/managed-plugin/tools/ProviderDataCli/ProviderDataCli.csproj -c Release
cd native/managed-plugin/tests/CanonicalHashGolden && dotnet run -c Release -- verify
```

Several Python tests call the Release ProviderDataCli (`bin/Release/net8.0/etch.dll`). With the .NET 8 SDK on
PATH they build it on first use; without `dotnet` they skip with that reason.

## The Altium plugin (Windows with Altium)

You need:

- Windows 10/11 x64 with Altium Designer installed and licensed;
- the .NET 8 SDK (`dotnet --list-sdks`);
- PowerShell 5.1 or 7, in a terminal opened with **Run as administrator** for the install step.

Easiest path, which builds, registers and starts the plugin and then runs `etch doctor`:

```powershell
pip install -e .
# close Altium first
etch setup --from-source            # --altium <version> when several Altium versions are installed
```

By hand, step by step:

```powershell
Set-ExecutionPolicy -Scope Process Bypass -Force
.\windows\build-plugin.ps1 -AltiumSystem 'C:\Program Files\Altium\<version>\System' [-Dotnet <path to dotnet.exe>]
.\windows\install-plugin.ps1
.\windows\configure-managed-http-listener.ps1 -Mode Loopback -AllowedRoots @('C:\Etch')
.\windows\start-managed-altium.ps1
etch doctor
```

`build-plugin.ps1` builds `Etch.Plugin` and `Etch.Worker` against the given `System` folder with
warnings as errors (including the banned-API analyzer, vendored under `vendor/nuget/`).

To make a zip that `etch setup --plugin-zip` accepts on another machine with the same Altium build:

```powershell
etch plugin package                 # -> dist/etch-plugin-<version>.zip + .sha256, with a manifest of module hashes
```

A package records the Altium modules it was built against; setup refuses it on a different Altium build
unless you pass `--force` (or build there with `--from-source`).

## After changing the plugin

- `etch selftest` (about 8 s) checks readiness, dialogs, the action catalogue and a refresh/converge/render
  round trip on a fixture.
- `etch upgrade check` (several minutes) runs the behavioural canary; run it after an Altium update too.
- If you added or changed an action, regenerate `generated/` (`python scripts/generate_api_surface.py`)
  and run the Python suite again.
