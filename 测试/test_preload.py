"""Check the two pre-connection WPF image archives without a game installation."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import update_editor


class PreloadTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.editor = Path(tmp.name) / "编辑器 [test]"
        self.assets = self.editor / "Resource/BeyondAssets"
        self.assets.mkdir(parents=True)
        for name in ("BeyondEditor.exe", "BeyondEditor.dll"):
            (self.editor / name).touch()
        self.profile = self.editor / "editor-profile.json"
        values = {}
        for name, key in (("assets.bin", "assetsMd5"), ("beyondeditorassets.bin", "editorAssetsMd5")):
            contents = name.encode()
            (self.assets / name).write_bytes(contents)
            values[key] = hashlib.md5(contents).hexdigest()
        self.profile.write_text(json.dumps(values), encoding="utf-8")

    def test_update_checks_bytes_before_installing(self):
        with patch.object(update_editor, "dotnet", return_value="dotnet"), patch.object(subprocess, "run"):
            update_editor.check(self.editor, self.profile)
            # A matching DLL and a file of the right length are insufficient.
            small = self.assets / "beyondeditorassets.bin"
            small.write_bytes(b"!" + small.read_bytes()[1:])
            with self.assertRaisesRegex(ValueError, "beyondeditorassets.bin"):
                update_editor.check(self.editor, self.profile)
            (self.assets / "assets.bin").unlink()
            with self.assertRaisesRegex(FileNotFoundError, "assets.bin"):
                update_editor.check(self.editor, self.profile)

    @unittest.skipUnless(shutil.which("powershell.exe"), "Windows PowerShell required")
    def test_launch_profiles(self):
        script = self.editor / "check.ps1"
        script.write_text(r'''
param($EnvironmentScript)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
. $EnvironmentScript
$binding = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'editor-profile.json') -Raw | ConvertFrom-Json
Assert-BeyondPreloadAssets $PSScriptRoot $binding
foreach ($name in 'assets.bin','beyondeditorassets.bin') {
    $path = Join-Path $PSScriptRoot ('Resource\BeyondAssets\' + $name)
    $original = [IO.File]::ReadAllBytes($path)
    [IO.File]::WriteAllBytes($path, [byte[]]::new($original.Length))
    try { Assert-BeyondPreloadAssets $PSScriptRoot $binding; throw 'accepted corrupt archive' }
    catch { if (!$_.Exception.Message.Contains($path) -or !$_.Exception.Message.Contains('-Force')) { throw } }
    [IO.File]::Delete($path)
    try { Assert-BeyondPreloadAssets $PSScriptRoot $binding -Official; throw 'accepted missing archive' }
    catch { if (!$_.Exception.Message.Contains($path) -or !$_.Exception.Message.Contains('官方启动器')) { throw } }
    [IO.File]::WriteAllBytes($path, $original)
}
Assert-BeyondPreloadAssets $PSScriptRoot $binding -Official
''', encoding="utf-8-sig")
        subprocess.run(["powershell.exe", "-NoProfile", "-File", script,
                        ROOT / "TCP平台/环境.ps1"], check=True, timeout=30)


if __name__ == "__main__":
    unittest.main()
