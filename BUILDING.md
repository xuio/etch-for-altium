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

`etch setup --from-source` and `etch dev` need this source checkout; an installed wheel refuses them with a
pointer here. `etch upgrade check` runs from either.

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

- Windows 10/11 x64 with Altium Designer installed;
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
.\windows\build-plugin.ps1 [-AltiumRefs <folder>] [-Dotnet <path to dotnet.exe>]
.\windows\install-plugin.ps1
.\windows\configure-managed-http-listener.ps1 -Mode Loopback -AllowedRoots @('C:\Etch')
.\windows\start-managed-altium.ps1
etch doctor
```

`build-plugin.ps1` builds `Etch.Plugin` and `Etch.Worker` with warnings as errors (including the banned-API
analyzer, vendored under `vendor/nuget/`). One etch build runs on every supported Altium, so it compiles against the
**oldest** supported Altium (26.10.1.5), not the installed one: a *reference set* is a folder with that Altium's
`X2.EXE` and its `System` folder, copied from an Altium 26.10.1.5 installation. Altium's binaries are proprietary:
keep the set outside the repository (default `C:\Etch\altium-refs\26.10.1.5`, or `-AltiumRefs <folder>` /
`ETCH_ALTIUM_REFS`) and never commit it. Without a reference set a development build falls back to the installed
Altium's `System` folder (`-AltiumSystem <folder>` picks another one). Altium 26.12 and later ship .NET 10
assemblies (System.Runtime 10.0), which a `net8.0` compilation cannot use, so the target framework follows the
reference set: `src/AltiumRuntime.props` reads the TargetFrameworkAttribute of `$(AltiumSystem)/Altium.SDK.dll` and
compiles for `net10.0-windows` against 26.12 (`net8.0-windows` against 26.10 or when the file is missing;
`-p:EtchAltiumRuntime=netN.0` overrides). Such a build needs the `Microsoft.WindowsDesktop.App.Ref` 10.0 pack in the
NuGet cache, which the offline package source does not carry: fetch it once with
`dotnet restore src/Etch.Worker/Etch.Worker.csproj -p:AltiumSystem=<26.12 System> -p:EnableWindowsTargeting=true --source vendor/nuget --source https://api.nuget.org/v3/index.json`.
`-Release` refuses anything but the 26.10.1.5 set, so released builds stay `net8.0` (that assembly also runs in .NET 10 Altium). The build records the Altium it
compiled against in its surface manifest (`compiled_against`).

The .NET SDK is pinned only where byte identity matters; the repository has no `global.json`, so development and
gate builds use any .NET 8+ SDK. `-Release` builds with SDK **8.0.424** only (selected through a `global.json` with
`rollForward: disable` in a private working folder; pass `-Dotnet <root>\dotnet.exe` or set `ETCH_DOTNET` when it is
not the default) and stops with the SDKs it found when it is missing. `scripts/check_deterministic_build.sh <scratch>`
pins the same SDK (`ETCH_SDK_ROOT=<dotnet root>`, else `DOTNET_ROOT`, else `dotnet` on PATH) and prints it. Every
build prints `ETCH_BUILD_SDK: <version>` and stamps it into the dlls (`system.ping` `worker.build.sdk`), so two builds
of one commit on the pinned SDK give the same Etch.Worker.dll and Etch.Plugin.dll bytes on Windows and macOS.

Draftsman is an Altium extension, not part of `System`, so the reference set also carries
`Extensions\Draftsman\Altium.Designer.PcbDrawing.dll`, copied from an Altium **26.12.2.9** installation (the extension
folder under `ProgramData\Altium\Altium Designer {id}\Extensions\Draftsman`). It is pinned by its sha256
(`etch_product.ALTIUM_DRAFTSMAN_SHA256`), because the file version of that assembly is always 1.0.0.0. A development
build passes it to the compiler when the set has it; `-Release` refuses a set without it or with another file.

The build also runs etch's own analyzer (`src/Etch.Analyzers`, compiled first against the Roslyn inside the .NET SDK,
so no package download). Its rule ETCH001 rejects any direct use of an Altium enum member, such as
`PCB.TV6_Layer.eV6_TopLayer`, and ETCH002 rejects a constant number cast to an Altium enum: C# would bake the number
into the build, and Altium renumbers enums between releases. Look the member up by name instead:
`AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer")`, `AltiumEnum.Is(layer, "eV6_TopLayer")`, or switch on
`AltiumEnum.NameOf(layer)` with string cases. `nameof(PCB.TV6_Layer.eV6_TopLayer)` stays allowed. The analyzer targets
the runtime of the SDK that builds it, so build with the `dotnet` CLI (as `build-plugin.ps1` does); a Visual Studio
build that runs the .NET Framework compiler cannot load it.

To make a zip that `etch setup --plugin-zip` installs on another machine:

```powershell
etch plugin package                 # -> dist/etch-plugin-<version>.zip + .sha256, with a manifest of module hashes
```

A package records the Altium modules it was built against. On a different Altium build setup installs it with a
note: the plugin checks every action against the running Altium when it loads, and writes wait for a
qualification ([docs/INSTALL.md](docs/INSTALL.md#after-an-altium-update)). A zip without that record is refused
(`PACKAGE_ALTIUM_UNKNOWN`) unless you pass `--force`.

## After changing the plugin

- `etch selftest` (about 8 s) checks readiness, dialogs, the action catalogue and a refresh/converge/render
  round trip on a fixture.
- `etch upgrade check` (a few minutes) runs the self test, one write case per action family on throwaway
  copies of bundled fixtures; run it after an Altium update too. What to check for a new Altium release:
  [docs/ALTIUM-UPDATES.md](docs/ALTIUM-UPDATES.md).
- If you added or changed an action, regenerate `generated/` (`python scripts/generate_api_surface.py`)
  and run the Python suite again.
