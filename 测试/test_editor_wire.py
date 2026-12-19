"""Windows integration test. Pass a built NativeSession.exe. No editor or game required."""
import hashlib
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "TCP平台" / "MCP"))
from editor_host import encode, pipe_call, sessions
from archive import number, message, only

XOR = bytes(i ^ 0xea for i in range(256))
PIN = number(1, 3)
PATH = "1017.f1.f3.f20.f1.f1.f3.f4.f3.f110.f2"
UNKNOWN = message(2047, b"\0\xff\0")

def value(leaf):
    return message(110, message(2, leaf))

def level(leaf, slot=1):
    key = number(2, 20000) + number(5, 9876)
    pin = message(1, PIN) + message(3, value(leaf))
    node = number(1, 7) + message(4, pin)
    graph = message(1, key) + message(2, b"Text\0") + message(3, node) + UNKNOWN
    tree = number(1, 4) + message(3, number(3, 2))
    root = number(1, 123) + message(6, message(1, tree)) + message(10, message(slot, message(1, graph)))
    return struct.pack(">5I", len(root)+20, 1, 0, 0, len(root)) + root + bytes(4)

def packet(command, body=b""):
    return struct.pack(">IHHI", len(body)+10, 0x656, command, len(body)) + body.translate(XOR) + b"\x06\x66"

def assert_log_filter(port):
    # A live loopback handshake must still deliver records AFTER an invalid file.
    with socket.create_connection(("127.0.0.1", port), timeout=15) as client, client.makefile("rb") as f:
        fence = number(1, 9) + message(2, b"test") + message(3, b"done")
        client.sendall(packet(1001) + packet(1025, number(5, 1)) + packet(1018, fence))
        received = {}
        for _ in range(100):
            size, = struct.unpack(">I", f.read(4))
            body = f.read(size)
            magic, command, count = struct.unpack(">HHI", body[:8])
            assert magic == 0x656 and count == size-10 and body[-2:] == b"\x06\x66"
            received.setdefault(command, []).append(body[8:-2].translate(XOR))
            if command == 1019:
                break
        assert 1019 in received and UNKNOWN in received[1017][0]
        assert received[3006] == [message(1, b"") + UNKNOWN]
        assert received[1026] == [message(4, b"") + UNKNOWN]
        assert received[3003] == [message(1, b"")]

@contextmanager
def start(host, path, temp):
    env = dict(os.environ, BEYOND_SESSION_LOGS=str(temp))
    with subprocess.Popen([host, path, "0"], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                          creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        try:
            for _ in range(120):
                found = next((s for s in sessions() if s["pid"] == proc.pid), None)
                if found:
                    yield found
                    return
                assert proc.poll() is None
                time.sleep(0.1)
            raise AssertionError("MCP pipe timeout")
        except Exception:
            for file in temp.glob("*.err.log"):
                print(file.read_text(encoding="utf8"))
            raise
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=10)

def change(session, action, **kwargs):
    return pipe_call(session["instance"], action, expectedRevision=session["revision"],
                     requestId=uuid4().hex, **kwargs)

def main(host):
    with tempfile.TemporaryDirectory() as temp:
        temp = Path(temp)
        account = temp / "456"
        path = account / "Beyond_Local_Save_Level/123/123.gil"
        path.parent.mkdir(parents=True)
        for slot in (1, 4):
            for leaf in (b"\0", b"\x0a\x05a", b"\x0e", b"\x08\x80", b"\x09\x01", b"\x0b", b"\x0c",
                         b"\x08" + b"\xff"*10, b"\x08\x01\x00"):
                raw = level(leaf, slot)
                path.write_bytes(raw)
                check = subprocess.run([host, "--check-level", path], capture_output=True, timeout=20)
                assert check.returncode == 2 and PATH.encode() in check.stderr and b"9876" in check.stderr, check
                assert path.read_bytes() == raw
        deep = b""
        for _ in range(35):
            deep = value(deep)
        path.write_bytes(level(deep))
        assert subprocess.run([host, "--check-level", path], capture_output=True, timeout=20).returncode == 2
        for folder, field in (("Beyond_Debug_Log", 1), ("Beyond_Performance_Report", 4)):
            directory = account / folder
            directory.mkdir()
            for name, payload in (("bad", message(field, b"\0")), ("ok", message(field, b"") + UNKNOWN)):
                (directory / (name+".gia")).write_bytes(struct.pack(">II", len(payload)+4, len(payload)) + payload)
        Path(str(path)+".logsettings.pb").write_bytes(b"\0")
        # A graph inside a valid GIA container, damaged only in the embedded pin value.
        export = temp / "Beyond_Local_Export"
        export.mkdir()
        row = only(only(level(b"\0")[20:-4], 10), 1)
        doc = message(1, number(2, 5) + number(4, 9876)) + message(13, message(1, row))
        body = message(1, doc)
        gia = struct.pack(">5I", len(body)+20, 1, 806, 0, len(body)) + body + struct.pack(">I", 1657)
        (export / "bad.gia").write_bytes(gia)
        good = level(number(1, 1))
        path.write_bytes(good)
        with start(host, path, temp) as session:
            assert "recoveryError" not in session
            assert_log_filter(session["port"])
            backup = change(session, "backup.create", label="wire-test")["data"]["id"]
            catalog = pipe_call(session["instance"], "catalog")["data"]
            imported = change(session, "import", catalogRevision=catalog["catalogRevision"],
                              sha256=hashlib.sha256(gia).hexdigest())
            assert imported["status"] == "error" and PATH in imported["error"]["message"], imported
            assert path.read_bytes() == good
            arguments = dict(family="20000", id="9876", nodeId="7", pinKeyBase64=encode(PIN),
                             valueBase64=encode(value(b"\0")))
            edits = [dict(operation="pin.set", arguments=arguments)]
            for preview in (True, False):
                result = change(session, "transaction", changes=edits, preview=preview)
                assert result["status"] == "error" and PATH in result["error"]["message"], result
                assert path.read_bytes() == good
            arguments["valueBase64"] = encode(value(number(1, 2)))
            ok = change(session, "transaction", changes=edits)
            assert ok["status"] == "ok" and path.read_bytes() == level(number(1, 2)), ok
        logs = next(temp.glob("*.err.log")).read_text(encoding="utf8")
        assert "3006 bad.gia" in logs and "1026 bad.gia" in logs
        damaged = level(b"\0")
        path.write_bytes(damaged)
        with start(host, path, temp) as session:
            assert PATH in session["recoveryError"]
            assert pipe_call(session["instance"], "snapshot")["error"]["code"] == "RECOVERY_REQUIRED"
            broken = change(session, "backup.create", label="damaged")["data"]["id"]
            assert change(session, "backup.restore", id=broken)["status"] == "error"
            assert change(session, "backup.restore", id=backup, preview=True)["status"] == "ok"
            assert path.read_bytes() == damaged
            restored = change(session, "backup.restore", id=backup)
            assert restored["revision"] == hashlib.sha256(good).hexdigest() and path.read_bytes() == good
            assert "recoveryError" not in pipe_call(session["instance"], "info")["data"]
            assert_log_filter(session["port"])
        print("PASS: nested graph pins, opaque bytes, TCP log isolation, MCP dry-run/save and recovery")

if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(strict=True))
