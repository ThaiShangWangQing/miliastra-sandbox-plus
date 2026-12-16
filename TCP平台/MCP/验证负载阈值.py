"""Check 1025.f7/f8 and MCP on temporary levels. No game or external service needed."""
import json
import os
from pathlib import Path
import struct
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent)]
from archive import message, number, only, values
from editor_host import HOST, Snapshot, pipe_call
from editor_tools import handle
from 验证信号编辑 import EditorPeer, host, digest


def save(config):
    body = number(1, 1073741846) + message(43, b"7.3.0")
    if config is not None:
        body += message(11, config)
    return struct.pack(">5I", len(body)+20, 1, 806, 3, len(body)) + body + struct.pack(">I", 1657)


def options(raw):
    return message(1, raw) + b"".join(message(i, b"") for i in range(2, 6))


def verify(exe):
    os.environ.pop("BEYOND_WPF_CONTEXT_73", None)
    tests = []
    with TemporaryDirectory(prefix="msp-limits-") as tmp:
        account = Path(tmp) / "123456"
        target = account / "Beyond_Local_Save_Level/1073741846/1073741846.gil"
        target.parent.mkdir(parents=True)
        folder = account / "Beyond_Performance_Report"
        folder.mkdir()
        record = number(1, 89) + message(2, b"test") + message(999, b"unknown")
        sample = folder / "load.gia"
        sample.write_bytes(struct.pack(">II", 1, len(record)) + record)
        original = digest(sample)
        target.write_bytes(save(options(number(15, 1))))
        with host(exe, target) as sid:
            ctx = only(Snapshot(pipe_call(sid, "snapshot")).context, 1)
            assert Path(only(ctx, 19).decode()) == folder
            assert all(not values(ctx, i) for i in range(12, 19))
            peer = EditorPeer(sid)
            try:
                cases = [
                    ("middle", options(number(15, 1)), 1, 2000, "gil.f11.f1.f15"),
                    ("low", options(number(15, 2)), 2, 1000, "gil.f11.f1.f15"),
                    ("high", options(number(15, 0)), 0, 4000, "gil.f11.f1.f15"),
                    ("high-omitted", options(b""), 0, 4000, "protobuf-default"),
                    ("reset", message(1, number(15, 1)), 2, 1000, "native-reset"),
                    ("new-session", None, 2, 1000, "new-session"),
                    ("unknown", options(number(15, 99)), None, None, "unsupported-grade"),
                    ("invalid", options(message(15, b"x")), None, None, "invalid-wire-type"),
                    ("last", options(number(15, 2) + number(15, 1)), 1, 2000, "gil.f11.f1.f15"),
                ]
                for name, config, grade, limit, source in cases:
                    before = save(config)
                    target.write_bytes(before)
                    peer.send(1025, number(5, 1))
                    expected = struct.pack("<BfBf", 61, limit, 69, limit) if limit else b""
                    assert peer.read(1025) == expected, name
                    assert peer.read(1026) == record, name
                    page = handle("editor_reports", dict(session=sid))["data"]
                    assert len(page["items"]) == 1 and not page["items"][0]["server"]["present"]
                    limits = page["loadLimits"]
                    assert limits["scope"] == "current-level" and limits["source"] == source
                    assert limits["grade"] == grade
                    assert limits["clientCompute"] == limits["clientMemory"] == limit
                    assert limits["clientComputeWarning"] == limits["clientMemoryWarning"] == (0.6*limit if limit else None)
                    assert limits["clientComputeOver"] == limits["clientMemoryOver"] == (1.5*limit if limit else None)
                    assert target.read_bytes() == before and digest(sample) == original
                    tests.append(name)
            finally:
                peer.close()
    return dict(cases=tests, reportUnchanged=True, context19=True, mcp=True)


if __name__ == "__main__":
    path = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else HOST / "bin/r3.22/NativeSession.exe"
    print(json.dumps(verify(path), ensure_ascii=False))
