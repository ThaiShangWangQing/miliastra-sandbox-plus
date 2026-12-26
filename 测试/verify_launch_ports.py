"""Test explicit bind errors and automatic editor ports without WPF or registry writes.

Run with the bundled Python and a compiled NativeSession.exe or .dll path.
"""
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verify_collaboration import level, host, pipe_call


def check(exe: Path, folder: Path):
    projects = []
    for index in range(3):
        project = folder / f"测试 [{index}] & copy!" / "777.gil"
        project.parent.mkdir()
        project.write_bytes(level())
        projects.append(project)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as busy:
        busy.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        busy.bind(("127.0.0.1", 0))
        busy.listen()
        reserved = busy.getsockname()[1]
        command = [exe] if exe.suffix == ".exe" else ["dotnet", exe]
        logs = folder / "logs"
        options = dict(os.environ, BEYOND_SESSION_LOGS=str(logs))
        result = subprocess.run([*command, projects[0], str(reserved)], capture_output=True,
                                env=options, creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
        assert result.returncode == 3, result.returncode
        log, = logs.glob("NativeSession-*.err.log")
        diagnostic = log.read_text("utf8")
        assert f"127.0.0.1:{reserved}" in diagnostic and "-Port" in diagnostic
        assert "Socket 10048" in diagnostic or "Socket 10013" in diagnostic
        with host(exe, projects[1]) as one, host(exe, projects[2]) as two:
            chosen = [pipe_call(session, "info")["data"]["port"] for session in (one, two)]
            assert len({*chosen, reserved}) == 3 and min(chosen) > 0, chosen
            for port in chosen:
                with socket.create_connection(("127.0.0.1", port), timeout=3):
                    pass
    assert all(project.read_bytes() == level() for project in projects)
    print("PASS: explicit collision diagnosed and two automatic loopback ports reachable")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="launcher-port-") as root:
        check(Path(sys.argv[1]).resolve(strict=True), Path(root))
