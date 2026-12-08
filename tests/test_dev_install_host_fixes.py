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
