"""Exercise the public stdio signal operations on isolated GIL copies. No game process is needed."""
import argparse
import asyncio
from contextlib import contextmanager
from hashlib import sha256
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
import uuid

from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from editor_host import Snapshot, pipe_call, num, only, values
from archive import message
from signal_tools import TYPES


def step(operation, **arguments):
    return {"operation": operation, "arguments": arguments}


def digest(file):
    return sha256(file.read_bytes()).hexdigest()


class EditorPeer:
    """Read the same local document frames consumed by the WPF editor."""
    def __init__(self, session):
        port = pipe_call(session, "info")["data"]["port"]
        self.socket = socket.create_connection(("127.0.0.1", port), timeout=20)
        self.input = self.socket.makefile("rb")
        self.send(1001, b"")
        self.read(1018)  # consume startup snapshot and close-on-disconnect callback

    def send(self, command, body):
        header = struct.pack(">IHHI", len(body)+10, 0x656, command, len(body))
        self.socket.sendall(header + bytes(v ^ 0xea for v in body) + b"\x06\x66")

    def read(self, command):
        for _ in range(512):
            length, start, actual, size = struct.unpack(">IHHI", self.input.read(12))
            assert length == size + 10 and start == 0x656
            body = self.input.read(size)
            assert self.input.read(2) == b"\x06\x66"
            if actual == command:
                return bytes(v ^ 0xea for v in body)
        raise AssertionError(f"did not receive {command}")

    def verify_created(self, target, registration):
        updated = self.read(1017)
        docs = [doc for group in values(updated, 1) for doc in values(group, 3)]
        signal, = [doc for doc in docs if num(only(doc, 1), 2) == 300]
        roles = [only(only(doc, 21), 1) for doc in docs if num(only(doc, 1), 2) == 23]
        assert len(roles) == 4
        assert {str(num(only(only(only(r, 1), 4), 1), 5)) for r in roles} == {
            registration[name + "Id"] for name in ("sender", "listener", "client", "script")}
        # Echo the complete registration with one definition withheld and then all four.
        before = digest(target)
        self.send(1024, message(2, message(2, signal)))
        for count in (3, 4):
            self.send(1014, b"".join(message(3, message(2, row)) for row in roles[:count]))
            self.read(1015)
            assert digest(target) == before

    def close(self):
        self.input.close()
        self.socket.close()


@contextmanager
def host(exe, target):
    before = set(os.listdir("//./pipe/"))
    command = [exe] if exe.suffix == ".exe" else ["dotnet", exe]
    env = dict(os.environ, BEYOND_SESSION_LOGS=str(target.parent / "logs"))
    proc = subprocess.Popen([*command, target, "0"], stdout=subprocess.PIPE, env=env,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    sid = None
    try:
        assert int(proc.stdout.readline()) > 0
        for _ in range(100):
            for pipe in set(os.listdir("//./pipe/")) - before:
                if not pipe.startswith("BeyondOfflineMcp-"):
                    continue
                candidate = pipe.removeprefix("BeyondOfflineMcp-")
                data = pipe_call(candidate, "info")["data"]
                if data["pid"] == proc.pid and Path(data["levelPath"]) == target:
                    sid = candidate
                    break
            if sid:
                break
            time.sleep(.1)
        assert sid
        yield sid
    finally:
        if sid and proc.poll() is None:
            pipe_call(sid, "close")
        try:
            proc.wait(8)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(8)


async def exercise(client, args, home):
    target = home / "1/Beyond_Local_Save_Level" / args.level.stem / args.level.name
    target.parent.mkdir(parents=True)
    shutil.copyfile(args.level, target)
    untouched = digest(args.level)
    signal = "MCP临时信号_" + uuid.uuid4().hex[:8]
    changed = signal + "_改名"

    async def call(tool, expected="ok", **fields):
        result = await client.call_tool(tool, {"session": sid, **fields})
        reply = result.structured_content
        assert reply and reply["status"] == expected, (tool, reply and reply.get("error"), result.content[:1])
        return reply

    async def read(op, name):
        return (await call("editor_invoke", operation=op, arguments={"name": name}))["data"]

    async def transact(steps, fail=False, preview=False):
        before = digest(target)
        reply = await call("editor_transaction", expected="error" if fail else "ok", changes=steps,
                           expectedRevision=before, requestId=uuid.uuid4().hex, preview=preview)
        if fail or preview:
            assert before == digest(target)
        else:
            assert reply["data"]["committed"] and reply["revision"] == digest(target)
        if not fail:
            return reply["data"]["results"]

    with host(args.exe, target) as sid:
        view = Snapshot(pipe_call(sid, "snapshot"))
        count = len((await call("editor_invoke", operation="signal.list", arguments={}))["data"]["signals"])
        server = next(key for key in view.graphs if key[0] == "20000")
        graph = dict(family=server[0], id=server[1])
        # A full rollback must leave no registration, role or pin allocation behind.
        create = step("signal.create", name=signal, parameters=[dict(name="目标", type="entity")])
        await transact([create, create], fail=True)
        await transact([create], preview=True)
        assert digest(target) == untouched
        peer = EditorPeer(sid) if not count else None
        try:
            fresh, = await transact([create])
            if peer:
                peer.verify_created(target, fresh)
                print("1017 registration, four definitions and 1024/1014/1015 round-trip passed")
        finally:
            if peer:
                peer.close()
        info = await read("signal.get", signal)
        assert len(info["roles"]) == 4 and info["parameters"][0]["type"] == "1"
        assert len({role["id"] for role in info["roles"].values()}) == 4
        assert all(info["roles"][k]["id"] == fresh[k + "Id"] for k in info["roles"])
        first = step("signal.place", name=signal, role="listener", nodeId="900001",
                     position={"x": 15, "y": 35}, **graph)
        second = step("signal.place", name=signal, role="sender", nodeId="900002",
                      position={"x": 450, "y": 35}, **graph)
        link = step("edge.link", **graph, **{"from": {"nodeId": "900001", "kind": 2, "index": 0},
                                              "to": {"nodeId": "900002", "kind": 1, "index": 0}})
        placed = [first, second, step("signal.place", name=signal, role="script", nodeId="900003",
                                     position={"x": 450, "y": 350}, **graph)]
        client_graph = next((k for k in view.graphs if k[0] == "20002"), None)
        if client_graph:
            placed.append(step("signal.place", name=signal, role="client", family=client_graph[0], id=client_graph[1],
                               nodeId="900004", position={"x": 480, "y": 360}))
        await transact(placed + [link])
        assert (await read("signal.references", signal))["total"] == len(placed)
        await transact([step("signal.delete", name=signal)], fail=True)
        await transact([step("signal.edit", name=signal, parameters=[])], fail=True)
        await transact([step("signal.rename", name=signal, newName=changed)])
        params = [dict(name="目标实体", type=1), dict(name="名称", type="string")]
        await transact([step("signal.edit", name=changed, parameters=params)])
        assert (await read("signal.get", changed))["roles"] == info["roles"]
        revision = digest(target)

    with host(args.exe, target) as sid:
        assert revision == digest(target)
        assert (await read("signal.references", changed))["total"] == len(placed)
        view = Snapshot(pipe_call(sid, "snapshot"))
        body = only(view.graphs[server][1], 1)
        nodes = {num(n, 1): n for n in values(body, 3)}
        for placement in placed:
            a = placement["arguments"]
            parent = only(view.graphs[a["family"], a["id"]][1], 1)
            node, = [n for n in values(parent, 3) if num(n, 1) == int(a["nodeId"])]
            meta, = [p for p in values(node, 4) if num(only(p, 1), 1) == 5
                     and num(only(p, 1), 2) == int(a["role"] == "client")]
            assert only(only(only(meta, 3), 105), 1).decode() == changed
            assert num(node, 9) == 3
        assert any(num(link, 1) == 900002 for pin in values(nodes[900001], 4) for link in values(pin, 5))
        remove = [step("node.remove", **{field: item["arguments"][field] for field in ("nodeId", "family", "id")})
                  for item in placed]
        await transact(remove + [step("signal.delete", name=changed)])
        assert len((await call("editor_invoke", operation="signal.list", arguments={}))["data"]["signals"]) == count
        view = Snapshot(pipe_call(sid, "snapshot"))
        assert all(("0", "23", "0", role["id"]) not in view.documents for role in info["roles"].values())
        for start in (0, 9):
            subset = list(TYPES.items())[start:start+9]
            params = [dict(name=f"测试{i}", type=name) for i, (_, name) in enumerate(subset)]
            await transact([step("signal.create", name=signal, parameters=params)])
            result = await read("signal.get", signal)
            assert [p["typeName"] for p in result["parameters"]] == [p["type"] for p in params]
            await transact([step("signal.delete", name=signal)])
        # Three-role legacy registration with a fourth definition in 7.2.
        if count:
            original = (await call("editor_invoke", operation="signal.list", arguments={}))["data"]["signals"][0]["name"]
            before = await read("signal.references", original)
            await transact([step("signal.rename", name=original, newName=changed)])
            after = await read("signal.references", changed)
            assert before["references"] == after["references"]
            print("existing roles", len(before["roles"]), "references", before["total"])
        # Export a dedicated graph so no unrelated references enter the GIA.
        created, = await transact([step("graph.create", family="20000", name="信号导出验证", folderId="2")])
        source_graph = {"family": "20000", "id": created["id"]}
        expected_types = {}
        changes = []
        for index, start in enumerate((0, 9)):
            name = signal + str(index)
            subset = list(TYPES.values())[start:start+9]
            expected_types[name] = subset
            params = [dict(name=f"测试{i}", type=t) for i, t in enumerate(subset)]
            changes.append(step("signal.create", name=name, parameters=params))
            changes.append(step("signal.place", name=name, role="listener", nodeId=str(index + 1),
                                position={"x": 0, "y": index * 300}, **source_graph))
        await transact(changes)
        gia = home / "Beyond_Local_Export/SignalTest.gia"
        await call("editor_invoke", operation="graph.export", arguments={**source_graph, "destination": str(gia)},
                   expectedRevision=digest(target), requestId=uuid.uuid4().hex)
        assert gia.is_file()

    # Import into an independent copy that has allocated four different role IDs.
    target = home / "2/Beyond_Local_Save_Level" / args.level.stem / args.level.name
    target.parent.mkdir(parents=True)
    shutil.copyfile(args.level, target)
    with host(args.exe, target) as sid:
        await transact([step("signal.create", name=signal + "_occupy")])
        catalog = (await call("editor_invoke", operation="asset.catalog", arguments={}))["data"]
        resource, = [item for item in catalog["files"] if item["name"] == gia.name]
        for copies in (1, 2):
            result = await call("editor_asset_import", package=resource["uri"],
                                catalogRevision=catalog["catalogRevision"], requestId=uuid.uuid4().hex,
                                expectedRevision=digest(target))
            assert result["data"]["addedGraphs"] == 1
            for name, expected in expected_types.items():
                imported = await read("signal.references", name)
                assert imported["total"] == copies and len(imported["roles"]) == 4
                assert [p["typeName"] for p in imported["parameters"]] == expected
        print("GIA export, cross-save import, role ID remap and reimport of all 18 parameter types passed")
    assert digest(args.level) == untouched
    print(args.level.name, "initial signals", count, "create, place, link, update, delete, rollback and restart passed")


async def run(args):
    with tempfile.TemporaryDirectory(prefix="signal-mcp-") as folder:
        root = Path(folder)
        code = "import sys,runpy;sys.path.insert(0,sys.argv.pop(1));runpy.run_module('server',run_name='__main__')"
        params = StdioServerParameters(command=sys.executable, args=["-B", "-X", "utf8", "-c", code, str(HERE)],
                                       env={"LOCALAPPDATA": str(root), "TEMP": str(root), "TMP": str(root)})
        async with Client(params, mode="2026-07-28", read_timeout_seconds=180) as client:
            await exercise(client, args, root)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level", type=Path)
    parser.add_argument("--exe", type=Path, default=HERE.parent/"原生路径还原-CSharp/bin/r3.21/NativeSession.exe")
    asyncio.run(run(parser.parse_args()))
