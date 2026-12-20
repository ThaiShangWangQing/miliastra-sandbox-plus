"""Exercise Windows PowerShell 5.1 and NTFS zone streams on private copies only."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "工具"))
from 刷新脚本校验 import SCRIPTS

ZONE = b"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/source.zip\r\n"


def stream(path):
    return Path(str(path) + ":Zone.Identifier")


@unittest.skipUnless(sys.platform == "win32", "Requires Windows and NTFS")
class Launchers(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name) / "中文 [下载] & !abc! (副本) %TEMP%"
        self.home.mkdir()
        for name in (*SCRIPTS, "check-scripts.cmd", "首次部署.cmd", "启动编辑器.cmd", "生成MCP配置.cmd",
                     "TCP平台/MCP/启动MCP.cmd"):
            dst = self.home / name
            dst.parent.mkdir(exist_ok=True, parents=True)
            shutil.copyfile(ROOT / name, dst)
        self.helper = self.home / "TCP平台/环境.ps1"
        self.control = self.home / "other.ps1"
        self.control.write_text("exit 89", encoding="utf-8-sig")
        stream(self.control).write_bytes(ZONE)
        if not stream(self.control).is_file():
            self.skipTest("NTFS streams unavailable")
        self.system = Path(os.environ["SystemRoot"]) / "System32"

    def run_cmd(self, name, code, answer=b"", policy=None):
        env = dict(os.environ)
        if policy:
            env["PSExecutionPolicyPreference"] = policy
        r = subprocess.run([self.system/"cmd.exe", "/d", "/v:off", "/c", ".\\" + name],
                           cwd=self.home, env=env, input=answer, capture_output=True, timeout=50)
        self.assertEqual(r.returncode, code, (r.stdout, r.stderr))
        self.assertEqual(stream(self.control).read_bytes(), ZONE)
        return r

    def test_nested_and_stdio_only_check(self):
        stream(self.helper).write_bytes(ZONE)
        for name in ("check-scripts.cmd --check", r"TCP平台\MCP\启动MCP.cmd", "生成MCP配置.cmd -Client Codex"):
            result = self.run_cmd(name, 3, b"N\r\n")
            self.assertEqual(result.stdout, b"")
            self.assertIn("环境.ps1", result.stderr.decode("utf-8"))
            self.assertEqual(stream(self.helper).read_bytes(), ZONE)

    def test_trust_only_after_confirmation(self):
        before = {}
        for name in SCRIPTS:
            path = self.home/name
            # The project can be checked out with LF or CRLF.
            data = path.read_bytes().replace(b"\r\n", b"\n")
            path.write_bytes(data if name == "start.ps1" else data.replace(b"\n", b"\r\n"))
            stream(path).write_bytes(ZONE)
            before[name] = hashlib.sha256(path.read_bytes()).digest()
        self.run_cmd("check-scripts.cmd --check", 3, b"Y\r\n")
        self.run_cmd("check-scripts.cmd", 3)
        self.assertTrue(all(stream(self.home/k).is_file() for k in SCRIPTS))
        self.run_cmd("check-scripts.cmd", 0, b"Y\r\n")
        self.assertTrue(all(not stream(self.home/k).exists() for k in SCRIPTS))
        for name, digest in before.items():
            self.assertEqual(hashlib.sha256((self.home/name).read_bytes()).digest(), digest)
        self.run_cmd("check-scripts.cmd --check", 0)

    def test_mismatch_and_missing_reject_before_changes(self):
        early = self.home / SCRIPTS[0]
        stream(early).write_bytes(ZONE)
        stream(self.helper).write_bytes(ZONE)
        with self.helper.open("ab") as f:
            f.write(b"\n# changed")
        result = self.run_cmd("首次部署.cmd -SkipEditor", 5, b"Y\r\n")
        self.assertIn(b"SHA-256", result.stderr)
        self.assertEqual(stream(early).read_bytes(), ZONE)
        self.helper.unlink()
        self.run_cmd("check-scripts.cmd --check", 5)
        self.assertEqual(stream(early).read_bytes(), ZONE)

    def test_explicit_restrictions(self):
        stream(self.helper).write_bytes(ZONE)
        for policy in ("AllSigned", "Restricted"):
            self.run_cmd("启动编辑器.cmd -ListLevels", 4, b"Y\r\n", policy)
            self.assertEqual(stream(self.helper).read_bytes(), ZONE)

    def test_source_config_path_and_zone(self):
        (self.home/"TCP平台/MCP/online_mcp.py").touch()
        stream(self.helper).write_bytes(ZONE)
        result = self.run_cmd("生成MCP配置.cmd -Client Claude -Online", 0, b"Y\r\n")
        config = json.loads(result.stdout)["mcpServers"]["beyond-online-editor"]
        self.assertEqual(Path(config["args"][-1]), self.home/"TCP平台/MCP/online_mcp.py")


if __name__ == "__main__":
    unittest.main()
