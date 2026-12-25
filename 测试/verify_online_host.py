"""Run python -B 测试/verify_online_host.py <NativeSession.exe> on Windows.

Exercise --online-read against synthetic files without starting WPF or the game.
"""
import argparse
from base64 import b64decode, b64encode
from hashlib import sha256
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "TCP平台")]
from archive import message as m, number as n, only
from test_graph_families import container

SESSION = "0123456789abcdef" * 2


def graph(node_id):
    key = n(1, 10000) + n(2, 20010) + n(3, 21001) + n(5, 1082130436)
    pin = m(1, n(1, 3)) + n(4, 1)
    return m(1, key) + m(2, "操控技能测试".encode()) + m(3, n(1, node_id) + m(4, pin))


def fingerprint(root):
    return {file.relative_to(root): (file.stat().st_mtime_ns,
                                     sha256(file.read_bytes()).digest() if file.is_file() else None)
            for file in root.rglob("*")}


def verify(exe, root):
    gil = root / "123/Beyond_Local_Save_Level/777/777.gil"
    gil.parent.mkdir(parents=True)
    script = n(1, 57) + m(2, b"plain") + m(5, b"print(123)")
    prefab = n(1, 1073741999) + n(2, 4)
    payload = (m(2, "只读测试".encode()) + m(4, m(1, prefab))
               + m(10, m(1, m(1, graph(1)))) + m(50, m(1, script)))
    gil.write_bytes(container(n(1, 777) + payload))
    env = dict(os.environ, BEYOND_SESSION_LOGS=str(root / "unexpected-logs"))
    env.pop("BEYOND_WPF_CONTEXT_73", None)
    count = 0

    def call(action, error=None, **kwargs):
        nonlocal count
        args = dict(session=SESSION, uid="123", levelId="777", action=action)
        args.update(kwargs)
        before = fingerprint(root)
        process = subprocess.run([str(exe), "--online-read", str(gil)], input=json.dumps(args).encode(),
                                 capture_output=True, cwd=root, env=env, timeout=30)
        assert process.returncode == 0 and not process.stderr, (action, process.stderr[:500])
        assert before == fingerprint(root), f"{action} changed files, directories or timestamps"
        reply = json.loads(process.stdout)
        count += 1
        if error:
            assert reply["status"] == "error" and reply["error"]["code"] == error, (action, str(reply)[:500])
            return
        assert reply["status"] == "ok" and reply["session"] == SESSION, (action, str(reply)[:500])
        assert reply["revision"] == sha256(gil.read_bytes()).hexdigest(), action
        return reply["data"]

    revision = sha256(gil.read_bytes()).hexdigest()
    # A running game may already have the save open for writing.
    with gil.open("r+b"):
        info = call("info", withLoadLimits=True, expectedRevision=revision.upper())
    assert info["levelPath"] == str(gil) and info["readOnly"] and info["loadLimits"]["grade"] == 2
    assert sorted(p["command"] for p in call("snapshot")["packets"]) == [1010, 1017, 1022]
    assert call("catalog")["files"] == []
    assert call("backup.list")["total"] == 0
    assert call("graph.inventory")["items"] == [
        dict(slot=1, family="20010", kind="21001", name="操控技能测试", id="1082130436")]

    pins = dict(family="20010", id="1082130436", nodeId="1")
    data = call("pin.list", **pins)
    assert data["total"] == 1 and data["source"] == "saved"
    # Node 5 is deliberately absent from the GIL.
    live = dict(pins, view="live", nodeId="5", nativeGraphBase64=b64encode(graph(5)).decode())
    assert call("pin.list", **live)["source"] == "live"
    call("pin.list", "OPERATION_FAILED", **dict(live, id="42"))
    call("pin.list", "INVALID_ARGUMENT", **dict(live, view="saved"))
    call("pin.list", "INVALID_ARGUMENT", **pins, view="live")
    assert any(r["code"] == "6103" and r["status"] == "unavailable" for r in call("validation.run")["results"])
    assert call("logSettings")["source"] == "default"
    assert b64decode(call("prefabPreview", id="1073741999")["updateBase64"], validate=True)

    package = b64decode(call("script.package", id="57")["scriptPackageBase64"], validate=True)
    assert struct.unpack(">5I", package[:20]) == (len(package) - 4, 1, 806, 3, len(package) - 24)
    assert struct.unpack(">I", package[-4:])[0] == 1657
    body = package[20:-4]
    assert only(only(only(body, 1), 35), 1) == script and only(body, 3).endswith(b"-777-\\57.gia")
    call("script.package", "NOT_FOUND", id="11")
    call("script.package", "INVALID_ARGUMENT", id="57", destination=str(root / "blocked.gia"))
    call("info", "SESSION_MISMATCH", uid="124")
    call("info", "SESSION_MISMATCH", levelId="888")
    call("info", "INVALID_ARGUMENT", session="0")
    call("snapshot", "REVISION_CONFLICT", expectedRevision="a" * 64)
    for action in ("backup.create", "backup.restore", "transaction", "export", "import", "setWatches",
                   "setLogSettings", "close", "ui.open", "graph.save", "graph.capture", "script.export", "run"):
        call(action, "UNSUPPORTED_OPERATION")

    # An expired backup and an unfinished restore must survive all queries.
    backups = gil.parent / "TCP平台备份"
    backups.mkdir()
    (backups / "777.gil.19990101T000000000Z.0123456789abcdef0123456789abcdef.bak").write_bytes(gil.read_bytes())
    pending = backups / "777.gil.mcp-pending"
    pending.mkdir()
    (pending / "restore.json").write_bytes(b"{}")
    exports = root / "Beyond_Local_Export"
    exports.mkdir()
    (exports / "test.gia").write_bytes(package)
    Path(str(gil) + ".logsettings.pb").write_bytes(n(2, 1))
    items = call("backup.list")["items"]
    assert len(items) == 1 and call("backup.get", id=items[0]["id"])["revision"] == revision
    assert call("catalog")["files"] == [dict(name="test.gia", size=len(package), sha256=sha256(package).hexdigest())]
    assert b64decode(call("logSettings")["requestBase64"], validate=True) == m(1, n(2, 1))

    gil.write_bytes(container(n(1, 778) + payload))
    call("info", "SESSION_MISMATCH")
    gil.write_bytes(container(payload))  # Legacy GIL without an internal ID.
    assert call("info")["levelId"] == "777"
    assert call("snapshot")["packets"]
    gil.write_bytes(b"invalid")
    call("info", "OPERATION_FAILED")
    print(f"PASS {count} online host checks. No files or timestamps changed during requests.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--temp-dir", type=Path)
    options = parser.parse_args()
    if not __debug__:
        parser.error("Run with Python assertions enabled.")
    with tempfile.TemporaryDirectory(prefix="online-host-", dir=options.temp_dir) as folder:
        verify(options.exe.resolve(strict=True), Path(folder).resolve())
