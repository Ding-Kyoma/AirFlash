"""Run the release verifier on temporary artifacts with synthetic MSI metadata and children."""

import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

SCRIPT = Path(os.environ.get("AIRFLASH_VERIFY_RELEASE_SCRIPT",
                             Path(__file__).resolve().parents[1] / "scripts/verify-release.ps1"))
SHELLS = [path for name in ("pwsh", "powershell") if (path := shutil.which(name))]
pytestmark = pytest.mark.skipif(os.name != "nt", reason="Windows executable version resource")

HARNESS = r"""
$ErrorActionPreference = 'Stop'
$global:scenario = $env:AIRFLASH_DIAGNOSTIC_CASE | ConvertFrom-Json
$global:observed = $null
$global:beforeStart = $null
$global:owned = $false
$global:product = [Diagnostics.FileVersionInfo]::GetVersionInfo("$pwd/packaged output/AirFlash.exe")
$parts = $product.FileMajorPart, $product.FileMinorPart, $product.FileBuildPart
$global:version = $parts -join '.'
$staleName = if ($scenario.entry -eq 'self') { 'self-check' } else { 'compat-check' }
$stale = Join-Path 'packaged output' ($staleName + '.json')
if (Test-Path -LiteralPath $stale -PathType Leaf) {
    @{ok=$true; version=$global:version} | ConvertTo-Json | Set-Content -LiteralPath $stale
}
New-Item -ItemType File -Path "packaged output/AirFlash-$version.msi" | Out-Null
@{ ok = $true; published_exe_sha256 = (Get-FileHash 'packaged output/AirFlash.exe').Hash } |
    ConvertTo-Json | Set-Content 'artifacts/compatibility/bundle-audit.json'
class MockInstaller {
    [object] OpenDatabase([string]$path, [int]$mode) { return $this }
    [object] OpenView([string]$query) { return $this }
    [void] Execute() {}
    [object] Fetch() { return $this }
    [string] StringData([int]$index) { return $global:version }
    [void] Close() {}
}
function New-Object([string]$ComObject) {
    if ($ComObject -ne 'WindowsInstaller.Installer') { throw 'Unexpected COM request' }
    return [MockInstaller]::new()
}
class MockChild {
    [bool] $Target
    [bool] $HasExited
    [int] $ExitCode
    [int] $Kills
    [int] $Disposals
    [Collections.Generic.List[int]] $Waits = [Collections.Generic.List[int]]::new()
    [bool] WaitForExit([int]$milliseconds) {
        $this.Waits.Add($milliseconds)
        if ($milliseconds -eq 30000) {
            if ($this.Target -and $global:scenario.wait_error) { throw 'Synthetic wait error' }
            if ($this.Target -and $global:scenario.timeout) { return $false }
            $this.HasExited = $true
        } elseif ($milliseconds -eq 5000) {
            if ($this.Target -and $global:scenario.cleanup -eq 'wait') { return $false }
        } else { throw "Unexpected wait $milliseconds" }
        return $this.HasExited
    }
    [void] Kill() {
        $this.Kills++
        if ($this.Target -and $global:scenario.cleanup -eq 'kill') { throw 'Synthetic kill error' }
        $this.HasExited = $true
    }
    [void] Dispose() {
        $this.Disposals++
        if ($this.Target -and $global:scenario.cleanup -eq 'dispose') {
            throw 'Synthetic dispose error'
        }
    }
}
function Start-Process([string]$FilePath, [string[]]$ArgumentList, [switch]$Wait,
                       [switch]$PassThru, [string]$WindowStyle) {
    if ($FilePath -ne (Resolve-Path 'packaged output/AirFlash.exe').Path -or !$PassThru -or
        $WindowStyle -ne 'Hidden' -or $ArgumentList.Count -ne 3 -or
        $ArgumentList[1] -ne '--output' -or
        $ArgumentList[2] -notmatch '^"(.+)"$') {
        throw 'Unexpected diagnostic invocation'
    }
    $path = $Matches[1]
    $entry = if ($ArgumentList[0] -eq '--self-check') { 'self' }
        elseif ($ArgumentList[0] -eq '--compat-check' -and (Test-Path $path -PathType Container)) {
            'invalid'
        }
        elseif ($ArgumentList[0] -eq '--compat-check') { 'compat' }
        else { throw 'Unexpected diagnostic mode' }
    $child = [MockChild]::new()
    $child.Target = $global:scenario.entry -eq $entry
    $child.ExitCode = if ($entry -eq 'invalid') { 1 } else { 0 }
    if ($child.Target) {
        $global:observed = $child
        $global:beforeStart = Test-Path -LiteralPath $path
        if ($Wait -and $global:scenario.timeout) { throw 'Unbounded diagnostic wait' }
        if ($global:scenario.start_error) { throw 'Synthetic start error' }
        if ($global:scenario.bad_exit) { $child.ExitCode = 7 }
        $global:owned = $true
    } elseif ($Wait) { $child.HasExited = $true }
    if ($entry -ne 'invalid') {
        if (!$child.Target -or $global:scenario.report -eq 'valid') {
            @{ok=$true; version=$global:version} | ConvertTo-Json | Set-Content -LiteralPath $path
        } elseif ($global:scenario.report -eq 'malformed') {
            Set-Content -LiteralPath $path '{broken'
        }
    }
    return $child
}
$problem = $null
$WarningPreference = 'Stop'
try { & $env:AIRFLASH_VERIFY_RELEASE_SCRIPT -Version $global:version -Directory 'packaged output' }
catch { $problem = $_.Exception.Message }
@{ error=$problem; child=$global:observed; owned=$global:owned; existed=$global:beforeStart } |
    ConvertTo-Json -Depth 5 -Compress | ForEach-Object { "AIRFLASH_DIAGNOSTIC_RESULT=$_" }
"""


@pytest.fixture(params=SHELLS or [None], ids=lambda shell: Path(shell).stem if shell else "none")
def run_case(request, tmp_path):
    if not request.param:
        pytest.skip("PowerShell required")
    package = tmp_path / "packaged output"
    package.mkdir()
    shutil.copyfile(sys.executable, package / "AirFlash.exe")
    (tmp_path / "artifacts/compatibility").mkdir(parents=True)

    harness = tmp_path / "verify-fixture.ps1"
    harness.write_text(HARNESS, encoding="ascii")

    # Let the selected PowerShell edition discover its own standard modules.
    child_env = {key: value for key, value in os.environ.items() if key.upper() != "PSMODULEPATH"}

    def run(entry="self", *, directory=False, **options):
        target = package / ("self-check.json" if entry == "self" else "compat-check.json")
        if directory:
            target.mkdir()
            (target / "keep").touch()
        else:
            target.write_text('{"ok":true,"version":"stale"}', encoding="utf-8")
        completed = subprocess.run(
            [request.param, "-NoProfile", "-NonInteractive", "-File", str(harness)],
            cwd=tmp_path, env={**child_env, "AIRFLASH_VERIFY_RELEASE_SCRIPT": str(SCRIPT),
                              "AIRFLASH_DIAGNOSTIC_CASE": json.dumps(
                                  {"entry": entry, "report": "valid", **options})},
            capture_output=True, text=True, timeout=15,
        )
        assert completed.returncode == 0, completed.stderr
        line, = (s for s in completed.stdout.splitlines()
                 if s.startswith("AIRFLASH_DIAGNOSTIC_RESULT="))
        return json.loads(line.split("=", 1)[1])

    return run


@pytest.mark.parametrize("entry", ["self", "compat", "invalid"])
def test_each_check_finishes_with_owned_handle_disposed(run_case, entry, tmp_path):
    result = run_case(entry)
    assert result["error"] is None, result
    assert result["existed"] is (entry == "invalid")
    assert result["child"]["Waits"] == [30000, 5000]
    assert result["child"]["Disposals"] == 1 and result["child"]["Kills"] == 0
    assert (tmp_path / "packaged output/SHA256SUMS.txt").is_file()
    assert (tmp_path / "artifacts/compatibility/host-check.json").is_file()


@pytest.mark.parametrize("entry,reason", [
    ("self", "Application self-check timed out."),
    ("compat", "Compatibility check timed out."),
    ("invalid", "Early diagnostic failure opened a blocking dialog or failed to exit."),
])
def test_timeout_settles_owned_child_and_preserves_original_reason(run_case, entry, reason):
    result = run_case(entry, timeout=True, cleanup="kill")
    assert result["error"] == reason, result
    assert result["child"]["Waits"] == [30000, 5000]
    assert result["child"]["Disposals"] == 1 and result["child"]["Kills"] == 1


@pytest.mark.parametrize("report", ["missing", "malformed"])
@pytest.mark.parametrize("entry", ["self", "compat"])
def test_current_report_must_be_fresh_and_parseable(run_case, report, entry):
    result = run_case(entry=entry, report=report)
    assert result["error"] and result["error"] != "Self-check version mismatch.", result
    assert result["existed"] is False
    assert result["child"]["Disposals"] == 1


@pytest.mark.parametrize("phase,cause", [
    ({"wait_error": True}, "Synthetic wait error"),
    ({"cleanup": "wait"}, "did not exit after cleanup"),
    ({"cleanup": "dispose"}, "Synthetic dispose error"),
    ({"bad_exit": True}, "Application self-check failed."),
])
def test_wait_and_cleanup_errors_surface(run_case, tmp_path, phase, cause):
    result = run_case(**phase)
    assert cause in result["error"], result
    assert result["child"]["Disposals"] == 1
    assert (tmp_path / "packaged output/self-check.json").is_file()


def test_invalid_output_probe_requires_exit_one(run_case):
    result = run_case("invalid", bad_exit=True)
    assert result["error"] == "Unexpected early diagnostic failure exit: 7"
    assert result["existed"] is True


def test_start_failure_does_not_clean_up_an_unowned_handle(run_case):
    result = run_case(start_error=True)
    assert result["error"] == "Synthetic start error" and result["owned"] is False
    assert not result["child"]["Waits"] and result["child"]["Disposals"] == 0


def test_existing_report_directory_is_preserved(run_case, tmp_path):
    result = run_case(directory=True)
    assert "not a file" in result["error"] and result["child"] is None
    assert (tmp_path / "packaged output/self-check.json/keep").is_file()
