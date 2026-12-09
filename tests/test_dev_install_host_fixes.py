"""`etch dev install` host script: site additionalWorkRoots are written only where an instance's allowedRoots contain
them, and the final health probe trusts exactly the listener certificate HTTP.sys binds now (after a renew the host
need not trust its own certificate), never every certificate."""

from __future__ import annotations

from pathlib import Path

WINDOWS = Path(__file__).resolve().parents[1] / "windows"


def test_key_helper_drops_work_roots_outside_each_files_allowed_roots():
    text = (WINDOWS / "set-server-json-keys.ps1").read_text()
    block = text[text.index("$droppedRoots = @()"):text.index("$status = if ($changes.Count -eq 0)")]
    assert "$key.Name -ceq 'additionalWorkRoots'" in block
    assert "$config.allowedRoots" in block                                   # this file's roots, not the site's
    assert "StartsWith($_ + '\\', [StringComparison]::OrdinalIgnoreCase)" in block  # containment, not a bare prefix
    assert "'(^|\\\\)\\.{1,2}(\\\\|$)'" in block                              # dot segments never count as inside
    assert "$droppedRoots += [string]$root" in block and "Write-Host (\"dropped:" in block
    # the filtered list is what is compared and written, never the site value
    assert "-NotePropertyValue $value" in block and "-NotePropertyValue $key.Value" not in block
    assert "dropped_work_roots = $droppedRoots" in text


def test_dev_install_reports_dropped_site_work_roots():
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text()
    keys_block = dev[dev.index("$siteConfigs = $null"):dev.index("Start-ScheduledTask -TaskName $launchTask")]
    assert "@keysTarget -JsonFile $siteKeys -Apply" in keys_block              # protection keys still reach every instance
    assert "dropped additionalWorkRoots outside allowedRoots" in keys_block and "$_.dropped_work_roots" in keys_block


def test_install_probe_pins_the_bound_listener_certificate():
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text()
    probe = dev[dev.index("public static class EtchPinnedProbe"):dev.index("Start-ScheduledTask -TaskName $launchTask")]
    assert "if (errors == SslPolicyErrors.None) return true;" in probe
    assert "if (certificate == null || string.IsNullOrEmpty(pinnedThumbprint)) return false;" in probe
    assert "new X509Certificate2(certificate).Thumbprint, pinnedThumbprint, StringComparison.OrdinalIgnoreCase" in probe
    assert "request.ServerCertificateValidationCallback = (sender, certificate, chain, errors) => Accept(" in probe
    assert "netsh http show sslcert ipport=\"${address}:$($target.Port)\"" in probe
    assert "[EtchPinnedProbe]::Get($Uri, (Get-EtchBoundListenerThumbprint $Uri), 2000)" in probe
    lowered = dev.lower()
    for blanket in ("skipcertificatecheck", "servicepointmanager", "=> true", "return true; }"):
        assert blanket not in lowered.replace("if (errors == sslpolicyerrors.none) return true;", "")
    loop = dev[dev.index("Start-ScheduledTask -TaskName $launchTask"):]
    assert 'Invoke-EtchProbe "$BaseUri/v1/health"' in loop and 'Invoke-EtchProbe "$BaseUri/v1/ready"' in loop
    assert "Invoke-RestMethod -Uri \"$BaseUri" not in loop


def test_install_probe_reports_the_http_status_it_got():
    # REPLAY4: a 403 (CLIENT_ADDRESS_NOT_ALLOWED) on the pinned probe was swallowed and reported as "does not answer".
    dev = (WINDOWS / "etch-dev-install-host.ps1").read_text()
    probe = dev[dev.index("public static class EtchPinnedProbe"):dev.index("function Get-EtchBoundListenerThumbprint")]
    assert "catch (WebException e)" in probe and "var refused = e.Response as HttpWebResponse;" in probe
    # Windows PowerShell 5.1 compiles Add-Type C# with C# 5: no exception filters, no `is` patterns (REPLAY5 live).
    assert ") when (" not in probe and " is HttpWebResponse" not in probe
    assert "null, e.Status, null);" in probe                    # no inner exception: GetBaseException() is this one
    assert '"HTTP " + status + " "' in probe                     # status and the bounded body (it carries the error code)
    assert probe.index("var status = (int)refused.StatusCode;") < probe.index("using (refused)")   # read before dispose
    helper = dev[dev.index("function Get-EtchProbeError"):dev.index("# Per instance: which process to stop")]
    assert "GetBaseException()" in helper and "[int]$response.StatusCode" in helper   # https (pinned) and http paths
    assert "does not answer" not in dev
    before = dev[dev.index("$before = $null"):dev.index("Start-ScheduledTask -TaskName $launchTask")]
    assert 'catch { $probeError = Get-EtchProbeError $_ }' in before
    running = before[before.index("(Get-ScheduledTask -TaskName $launchTask).State -eq 'Running'"):]
    assert "$BaseUri/v1/health failed ($probeError)" in running.split("\n")[1]
    loop = dev[dev.index("$deadline = (Get-Date).AddSeconds($WaitSeconds)"):]
    assert loop.count("catch { $probeError = Get-EtchProbeError $_ }") == 2
    assert all("last probe: $probeError" in line for line in loop.splitlines() if line.lstrip().startswith(("if ($InstanceId) { throw", "throw ")))
