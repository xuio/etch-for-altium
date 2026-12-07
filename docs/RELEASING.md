# Releasing etch (maintainers)

A release has two halves. The plugin zip compiles against Altium's own DLLs, so it is built on a Windows
machine with Altium. The wheel is built by the release workflow on GitHub, which also pins the zip's sha256
into the wheel and attests every asset. What the attestations prove: [SECURITY.md](../SECURITY.md#verify-a-release).

1. **Version.** Set `version` in `pyproject.toml`, update `CHANGELOG.md`, merge, and tag the commit `vX.Y.Z`.
2. **Plugin zip (Windows, Altium installed, same tag checked out).**

   ```powershell
   .\windows\build-plugin.ps1 -Release -AltiumRefs C:\Etch\altium-refs\26.10.1.5
   etch plugin package --release        # -> dist\etch-plugin-X.Y.Z.zip; refuses a build with the test channel
   ```

   The release compiles against the **pinned reference set (Altium 26.10.1.5)**, never the installed one, so the one
   zip runs on every supported Altium (26.12 and later; `etch_product.ALTIUM_MINIMUM_SUPPORTED`). `-AltiumRefs` names a folder with that Altium's `X2.EXE` and `System`
   folder copied from an Altium 26.10.1.5 installation (default `ETCH_ALTIUM_REFS`, else
   `C:\Etch\altium-refs\26.10.1.5`); it stays outside the repository because Altium's binaries are proprietary.
   The set also holds `Extensions\Draftsman\Altium.Designer.PcbDrawing.dll` from Altium 26.12.2.9 (Draftsman is an
   extension, not in `System`); `-Release` checks its sha256 against `etch_product.ALTIUM_DRAFTSMAN_SHA256`.
   `build-plugin.ps1 -Release` stops with a clear message when the set is missing, incomplete or another Altium
   version, and `etch plugin package --release` refuses a build whose surface manifest says it compiled against
   anything else (`PACKAGE_ALTIUM_REFS`). The zip records `altium_compiled_against`.

   `-Release` keeps any build overlay but never the test-only approval channel or names from before the
   project was renamed; `--release` scans the DLLs for both and records `test_host_approvals: false` and
   `legacy_names: false` in the zip.

   Install that zip on the release host, run `etch upgrade check` there, and refresh the committed upgrade-gate
   baseline from the same build: `etch call system.upgrade_gate.fingerprint` writes the fingerprint, then
   `python scripts/generate_upgrade_gate_fixture.py --fingerprint <fingerprint.json>` rewrites
   `config/upgrade-gate-baseline.json` (`--check` confirms it). Commit it with the version change.
3. **Draft release.** Create a draft release for the tag and upload `etch-plugin-X.Y.Z.zip` only (no
   `.sha256` file; the workflow ignores one).
4. **Workflow.** Run *release* (Actions tab, or `gh workflow run release.yml -f tag=vX.Y.Z`). It checks the
   tag against `pyproject.toml`, stamps the zip's sha256 (`scripts/stamp_release_pin.py`, which refuses a zip
   not compiled against the pinned 26.10.1.5 reference set), builds the wheel,
   checks that the wheel pins the zip, attests the wheel and every asset on the draft, and uploads the wheel.
   The job summary lists every sha256.
5. **Check and publish.** Download both files and run `gh attestation verify <file> --repo <owner>/<repo>`
   on each, then `pip install` the wheel on a clean Windows machine and run `etch setup --plugin-zip
   etch-plugin-X.Y.Z.zip --dry-run`. Publish the draft.

**Windows installer.** After step 4, run *installer* (`gh workflow run installer.yml -f tag=vX.Y.Z`). It
downloads the wheel, the plugin zip and their attestations from the draft, builds
`etch-for-altium-setup-X.Y.Z.exe` (`scripts/build-installer.ps1`, which refuses unless the wheel pins the zip
and both attestations verify), signs it for etch's update check, attests the `.exe` and its `.sig` and uploads
both to the draft. Do this before you publish: installed etch versions offer the update to their users once the
release is published (not while it is a draft or a prerelease).

## Update signing key

Installed etch versions update themselves only to an installer signed with the project's Ed25519 key
([SECURITY.md](../SECURITY.md#automatic-updates-windows-installer)). The installer workflow signs
`etch-for-altium-setup-X.Y.Z.exe` with the private key in the repository secret `ETCH_UPDATE_SIGNING_KEY` and
uploads `etch-for-altium-setup-X.Y.Z.exe.sig`: one line, the base64 of the raw 64-byte Ed25519 signature over
the installer bytes. The installed etch carries the public key in `config/update-signing-key.pub`.

Create the key once, on a machine you trust, and keep the private key offline (for example on an encrypted
USB stick in a safe, plus a second copy elsewhere):

```sh
openssl genpkey -algorithm ed25519 -out etch-update.key
gh secret set ETCH_UPDATE_SIGNING_KEY --repo xuio/etch-for-altium < etch-update.key
openssl pkey -in etch-update.key -pubout        # paste the output over config/update-signing-key.pub
```

Replace the whole of `config/update-signing-key.pub` with the `-----BEGIN PUBLIC KEY-----` block and merge it
before you tag (step 1): the wheel of the tag ships it. The installer workflow fails, and so publishes no
installer, when:
- the secret is missing;
- the secret is not the private half of the shipped public key (or the file is still the placeholder);
- the signature does not verify with etch's own verifier (`scripts/check_update_signature.py`).

An etch built with the placeholder file installs no update at all; its users update by hand.

**Lost or leaked key.** Create a new key as above, set the secret again and ship the new public key in the next
release. Installed versions still trust only the old key, so they cannot update to that release by themselves:
announce it in the release notes and the README so users install it by hand once; from then on the new key is
used. If the old private key leaked, also say so in a security advisory; anyone holding it could sign an
installer that older etch versions accept, as long as it is also published as a release asset on this
repository (the updater only downloads from the GitHub release of xuio/etch-for-altium).

**Known-good Altium list.** The release carries `etch-altium-compat.json` and `etch-altium-compat.json.sig`
(one line, base64 of the raw Ed25519 signature over the JSON bytes, same key as the installer). Installed etch
versions fetch it from the newest release in `etch update check`, check the GitHub digest and the signature and
never accept a lower `serial` than the one they already hold. A copy ships inside etch as package data
`config/etch-altium-compat.json` (+ `.sig`), so a fresh install is qualified offline: commit the signed pair
before you tag (build it with `scripts/make_altium_compat_list.py`, see "Publishing a maintainer-list entry" in
[ALTIUM-UPDATES.md](ALTIUM-UPDATES.md); sign it with `scripts/sign-altium-compat-list.sh <private key> etch-altium-compat.json`,
which writes the `.sig` and verifies it against the shipped public key) and add both names to `etch_resources.SHIPPED` and the pyproject package-data list (until then
`etch_resources.OPTIONAL` lets a build ship without them).

**Offline workstation bundle (optional).** Build it after step 4 with the released wheel in the wheelhouse
(`windows\package-offline-workstation.ps1`), upload it to the draft and run the workflow again: it attests
every asset it finds. Give users the bundle's sha256 for `install.ps1 -ExpectedBundleSha256`.

Never re-upload a different zip under the same version: the wheel already pins the first one. Build a new
version instead.

**Building the installer locally.** On Windows with Inno Setup 6, Python 3.12 and `gh`:

```powershell
.\scripts\build-installer.ps1 -Version X.Y.Z -Repo xuio/etch-for-altium `
  -Wheel etch_for_altium-X.Y.Z-py3-none-any.whl -PluginZip etch-plugin-X.Y.Z.zip
```

Next to each file there must be `<file>.attestation.jsonl`, saved from
`gh attestation download <file> --repo xuio/etch-for-altium`. The script builds nothing in any of these cases:
- the wheel does not embed the zip's sha256 and version;
- a sidecar is missing or does not name its file;
- `gh attestation verify` fails for either file;
- `windows/installer/requirements-installer.txt` has an entry without an exact version and a sha256, or does
  not pin a dependency of the wheel.

The dependencies (Pillow, resvg-py) are installed with `pip --require-hashes` from that file only, and the
etch wheel itself with `--no-deps`. There is no override.
