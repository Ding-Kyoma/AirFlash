"""Check package cleanup in a temporary checkout with every removal intercepted."""

import json
import os
import shutil
import subprocess
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[1] / "scripts/build-package.ps1"
PWSH = shutil.which("pwsh")
pytestmark = pytest.mark.skipif(os.name != "nt" or not PWSH, reason="Windows PowerShell 7 required")

HARNESS = r"""
$ErrorActionPreference = 'Stop'
$plan = $env:AIRFLASH_CLEANUP_TEST | ConvertFrom-Json
$removed = [Collections.Generic.List[string]]::new()
function Remove-Item([string]$LiteralPath, [switch]$Recurse, [switch]$Force) {
    $removed.Add($LiteralPath)
    if ($plan.package) { throw 'Unexpected cleanup before validating the package outputs.' }
}
function Get-ChildItem {
    [CmdletBinding()] param([string]$LiteralPath, [switch]$Force)
    if ($plan.denied -eq $LiteralPath) { throw 'Synthetic enumeration failure.' }
    Microsoft.PowerShell.Management\Get-ChildItem @PSBoundParameters
}
. $plan.script
if ($plan.link) { New-Item -ItemType Junction -Path $plan.link -Target $plan.external | Out-Null }
$failure = $null
try {
    if ($plan.package) {
        New-AirFlashPackage -Context @{ RepoRoot = $plan.root } -Version '0.4.0' `
            -InformationalVersion '0.4.0' -BuildDirectory (Join-Path $plan.root 'build') `
            -OutputDirectory $plan.target -CompatibilityArtifacts (Join-Path $plan.root 'audit')
    } else {
        Remove-AirFlashBuildDirectory -RepoRoot $plan.root -Path $plan.target
    }
} catch { $failure = $_.Exception.Message }
@{ removed = $removed.ToArray(); error = $failure } | ConvertTo-Json -Compress
"""


def check(root, target, *, link=None, external=None, denied=None, package=False):
    plan = {
        "script": str(SCRIPT), "root": str(root), "target": str(target),
        "link": str(link or ""), "external": str(external or ""),
        "denied": str(denied or ""), "package": package,
    }
    result = subprocess.run(
        [PWSH, "-NoProfile", "-NonInteractive", "-Command", HARNESS],
        env={**os.environ, "AIRFLASH_CLEANUP_TEST": json.dumps(plan)},
        check=True, capture_output=True, encoding="utf-8", timeout=25,
    )
    return json.loads(result.stdout)


@pytest.mark.parametrize("exists", [False, True])
def test_ordinary_development_output(tmp_path, exists):
    root = tmp_path / "checkout"
    parent = root / "build"
    parent.mkdir(parents=True)
    target = parent / "dev"
    if exists:
        (target / "published").mkdir(parents=True)
    assert check(root, target) == {"removed": [str(target)] if exists else [], "error": None}


@pytest.mark.parametrize("placement", ["above-checkout", "parent", "missing-child", "nested"])
def test_reparse_points_preserve_external_files(tmp_path, placement):
    external = tmp_path / "outside"
    external.mkdir()
    sentinel = external / "keep.txt"
    sentinel.write_text("keep", encoding="utf-8")
    root = tmp_path / "checkout"
    if placement == "above-checkout":
        (external / "checkout" / "build").mkdir(parents=True)
        link = tmp_path / "alias"
        root = link / "checkout"
        target = root / "build"
    else:
        root.mkdir()
        link = root / "build"
        target = link / "dev"
        if placement == "parent":
            (external / "dev").mkdir()
        if placement == "nested":
            link.mkdir()
            target, link = link, link / "junction"
    result = check(root, target, link=link, external=external)
    assert result["removed"] == []
    assert "reparse point" in result["error"]
    assert sentinel.read_text(encoding="utf-8") == "keep"


def test_unsafe_output_preserves_existing_build(tmp_path):
    root = tmp_path / "checkout"
    (root / "build").mkdir(parents=True)
    (root / "dist").mkdir()
    result = check(root, root / "dist", denied=root / "dist", package=True)
    assert result == {"removed": [], "error": "Synthetic enumeration failure."}


@pytest.mark.parametrize("target_kind", ["root", "sibling", "traversal", "case-variant"])
def test_cleanup_requires_a_strict_checkout_descendant(tmp_path, target_kind):
    root = tmp_path / "checkout"
    root.mkdir()
    target = {
        "root": root,
        "sibling": tmp_path / "checkout-other" / "build",
        "traversal": root / ".." / "external" / "build",
        "case-variant": tmp_path / "CHECKOUT" / "build",
    }[target_kind]
    result = check(root, target)
    assert result["removed"] == []
    assert "Unsafe cleanup target" in result["error"]
