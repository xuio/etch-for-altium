# Releasing etch (maintainers)

A release has two halves. The plugin zip compiles against Altium's own DLLs, so it is built on a Windows
machine with Altium. The wheel is built by the release workflow on GitHub, which also pins the zip's sha256
into the wheel and attests every asset. What the attestations prove: [SECURITY.md](../SECURITY.md#verify-a-release).

1. **Version.** Set `version` in `pyproject.toml`, update `CHANGELOG.md`, merge, and tag the commit `vX.Y.Z`.
2. **Plugin zip (Windows, Altium installed, same tag checked out).**

   ```powershell
   .\windows\build-plugin.ps1 -Release -AltiumSystem 'C:\Program Files\Altium\<version>\System'
   etch plugin package --release        # -> dist\etch-plugin-X.Y.Z.zip; refuses a build with the test channel
   ```

   `-Release` keeps any build overlay but never the test-only approval channel or names from before the
   project was renamed; `--release` scans the DLLs for both and records `test_host_approvals: false` and
   `legacy_names: false` in the zip.
3. **Draft release.** Create a draft release for the tag and upload `etch-plugin-X.Y.Z.zip` only (no
   `.sha256` file; the workflow ignores one).
4. **Workflow.** Run *release* (Actions tab, or `gh workflow run release.yml -f tag=vX.Y.Z`). It checks the
   tag against `pyproject.toml`, stamps the zip's sha256 (`scripts/stamp_release_pin.py`), builds the wheel,
   checks that the wheel pins the zip, attests the wheel and every asset on the draft, and uploads the wheel.
   The job summary lists every sha256.
5. **Check and publish.** Download both files and run `gh attestation verify <file> --repo <owner>/<repo>`
   on each, then `pip install` the wheel on a clean Windows machine and run `etch setup --plugin-zip
   etch-plugin-X.Y.Z.zip --dry-run`. Publish the draft.

**Windows installer.** After step 4, run *installer* (`gh workflow run installer.yml -f tag=vX.Y.Z`). It
downloads the wheel, the plugin zip and their attestations from the draft, builds
`etch-for-altium-setup-X.Y.Z.exe` (`scripts/build-installer.ps1`, which refuses unless the wheel pins the zip
and both attestations verify), attests it and uploads it to the draft. Do this before you publish.

**Offline workstation bundle (optional).** Build it after step 4 with the released wheel in the wheelhouse
(`windows\package-offline-workstation.ps1`), upload it to the draft and run the workflow again: it attests
every asset it finds. Give users the bundle's sha256 for `install.ps1 -ExpectedBundleSha256`.

Never re-upload a different zip under the same version: the wheel already pins the first one. Build a new
version instead.
