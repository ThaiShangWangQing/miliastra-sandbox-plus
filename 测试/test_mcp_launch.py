"""Windows MCP launch tests. No live levels, WPF, WMI, or policy changes."""
import json
from contextlib import nullcontext
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

if sys.platform == "win32":
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "TCP平台/MCP"))
    import editor_host as host


@unittest.skipUnless(sys.platform == "win32", "Windows launchers")
class LaunchChecks(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "中文 [测试] & !MCP! %TEMP% (1)"
        self.root.mkdir()
        self.level = self.root / "123 & !TEST! %TEMP%.gil"
        self.level.touch()
        self.request = dict(levelPath=str(self.level))
        self.session = dict(levelPath=str(self.level), connections=1)
        for mock in (patch.object(host, "PROJECT", self.root / "TCP平台"),
                     patch.object(host, "HOST", self.root / "TCP平台/原生路径还原-CSharp"),
                     patch.object(host, "sessions", side_effect=[[], [self.session]])):
            mock.start()
            self.addCleanup(mock.stop)

    def stub(self, code):
        # Exercise the system cmd.exe with a harmless check-only entry point.
        (self.root / "message.txt").write_bytes("测试诊断".encode("utf8"))
        (self.root / "check-scripts.cmd").write_bytes((
            '@echo off\r\nif not "%~1"=="--check" exit /b 8\r\n'
            'if not "%~2"=="" exit /b 9\r\n'
            'type message.txt 1>&2\r\n'
            f'exit /b {code}\r\n').encode("ascii"))

    def test_success_passes_level_only_as_powershell_argument(self):
        self.stub(0)
        real = subprocess.run

        def run(cmd, **kw):
            self.assertEqual(kw["env"]["PSMODULEPATH"], str(Path(host.POWERSHELL).parent / "Modules"))
            if cmd[0] != host.POWERSHELL:
                self.assertEqual(kw["stdin"], subprocess.DEVNULL)
                self.assertNotIn(str(self.level), cmd)
                return real(cmd, **kw)
            self.assertIn("-NonInteractive", cmd)
            self.assertEqual(cmd[cmd.index("-ExecutionPolicy") + 1], "RemoteSigned")
            self.assertEqual(cmd[cmd.index("-LevelFile") + 1], str(self.level.resolve()))
            return subprocess.CompletedProcess(cmd, 0)

        with patch.object(host, "_strict_process_policy", return_value=False), \
                patch.object(subprocess, "run", side_effect=run) as calls:
            self.assertEqual(host.launch_owned(self.request), self.session)
            self.assertEqual(calls.call_count, 2)

    def test_downloaded_blocked_and_other_errors_stop_before_powershell(self):
        with patch.object(host, "_strict_process_policy", return_value=False):
            for code, text in ((3, "首次部署.cmd"), (4, "策略"), (7, "退出码 7")):
                self.stub(code)
                with self.subTest(code=code), self.assertRaises(host.Failure) as caught:
                    host._check_wpf_scripts(dict(os.environ), False)
                self.assertIn(text, str(caught.exception))
                self.assertIn("测试诊断", str(caught.exception))

    def test_missing_check_never_uses_path(self):
        with patch.object(host, "_strict_process_policy", return_value=False), \
                patch.object(subprocess, "run") as run:
            with self.assertRaisesRegex(host.Failure, "check-scripts.cmd"):
                host.launch_owned(self.request)
            run.assert_not_called()

    def test_strict_caller_survives_launcher_handoff(self):
        def run(cmd, **kw):
            self.assertEqual(kw["env"]["PSMODULEPATH"], str(Path(host.POWERSHELL).parent / "Modules"))
            req = json.loads((self.root / "request.json").read_text("utf8"))
            self.assertIs(req["strictCallerPolicy"], True)
            with patch.object(host, "_strict_process_policy", return_value=False), \
                    patch.object(subprocess, "run") as child:
                with self.assertRaisesRegex(host.Failure, "策略") as caught:
                    host.launch_owned(req)
                child.assert_not_called()
            (self.root / "result.json").write_text(json.dumps({"error": str(caught.exception)}), "utf8")
            return subprocess.CompletedProcess(cmd, 0)

        with patch.object(host, "_strict_process_policy", return_value=True), \
                patch.object(tempfile, "TemporaryDirectory", return_value=nullcontext(str(self.root))), \
                patch.object(subprocess, "run", side_effect=run):
            with self.assertRaisesRegex(host.Failure, "策略"):
                host.launch(dict(self.request, strictCallerPolicy=False))

    def test_powershell_module_search_is_isolated(self):
        with patch.dict(os.environ, {"PSMODULEPATH": "PowerShell7Modules"}):
            env = host._powershell_environment()
            self.assertEqual(os.environ["PSMODULEPATH"], "PowerShell7Modules")
            result = subprocess.run(
                [host.POWERSHELL, "-NoProfile", "-NonInteractive", "-Command",
                 "$ErrorActionPreference='Stop'; Get-ExecutionPolicy -List | Out-Null; "
                 "Get-Command New-CimInstance,Invoke-CimMethod,Get-NetTCPConnection | Out-Null"],
                env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=30,
                creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(result.returncode, 0, host._launch_diagnostic(result.stderr))

    def test_existing_connection_needs_no_new_script(self):
        with patch.object(host, "sessions", return_value=[self.session]), \
                patch.object(subprocess, "run") as run:
            self.assertEqual(host.launch_owned(self.request), self.session)
            run.assert_not_called()

    def test_diagnostic_encodings(self):
        self.assertEqual(host._launch_diagnostic("中文".encode("utf-8-sig")), "中文")
        message = "执行策略".encode("oem", errors="replace")
        self.assertEqual(host._launch_diagnostic(message), message.decode("oem"))


if __name__ == "__main__":
    unittest.main()
