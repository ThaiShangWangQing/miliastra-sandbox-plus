"""Exercise creation, extraction and rewiring through public MCP on temporary GIL copies."""
import argparse
import asyncio
from pathlib import Path
import shutil
import sys
import tempfile
import uuid

from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from 验证信号编辑 import host, step, digest, EditorPeer
from editor_host import Snapshot, pipe_call, encode, num, only, values
from archive import number, message


def builtin(identifier):
    return encode(number(1, 10001) + number(2, 20000) + number(3, 22000) + number(5, identifier))


async def exercise(client, source, exe, folder):
    target = folder / source.name
    shutil.copyfile(source, target)
    original = digest(source)

    async def read(op, **arguments):
        result = await client.call_tool("editor_invoke", dict(session=sid, operation=op, arguments=arguments))
        response = result.structured_content
        assert response and response["status"] == "ok", (op, response)
        return response["data"]

    async def transaction(*steps, fail=False, preview=False):
        before = digest(target)
        result = await client.call_tool("editor_transaction", dict(session=sid, changes=list(steps),
            requestId=uuid.uuid4().hex, expectedRevision=before, preview=preview))
        response = result.structured_content
        assert response and response["status"] == ("error" if fail else "ok"), (steps, response)
        if fail or preview:
            assert digest(target) == before
        if not fail:
            assert response["data"]["committed"] != preview
            return response["data"]["results"]

    with host(exe, target) as sid:
        existing = (await read("compound.list"))["compounds"]
        for entry in existing:
            detail = await read("compound.get", id=entry["id"])
            assert detail["implementationId"] == entry["implementationId"]
        view = Snapshot(pipe_call(sid, "snapshot"))
        filters = [gid for (family, gid) in view.graphs if family == "20001"]
        if filters:
            graph = dict(family="20001", id=filters[0])
            await transaction(step("graph.properties.set", **graph, filterInterval=.125))
            assert (await read("graph.properties.get", **graph))["filterInterval"] == .125
        a, b = await transaction(step("compound.create", name="验收复合甲"), step("compound.create", name="验收复合乙"))
        await transaction(step("compound.bind", id=a["id"], implementationId=b["implementationId"]), fail=True)
        await transaction(step("compound.bind", id=a["id"], implementationId=b["implementationId"], swap=True))
        assert (await read("compound.get", id=a["id"]))["implementationId"] == b["implementationId"]
        inner = dict(family="20000", id=b["implementationId"])
        await transaction(step("node.instantiate", **inner, nodeId="1", definitionKeyBase64=a["definitionKeyBase64"]), fail=True)
        await transaction(step("node.instantiate", **inner, nodeId="1", definitionKeyBase64=builtin(69)),
                          step("compound.edit", id=a["id"], description="说明", pins=[
                                {"kind": 1, "targets": [{"nodeId": "1", "index": 0}]},
                                {"kind": 3, "name": "目标", "targets": [{"nodeId": "1", "index": 0}]}]))
        detail = await read("compound.get", id=a["id"])
        assert detail["description"] == "说明" and len(detail["pins"]) == 2
        await transaction(step("node.remove", **inner, nodeId="1"), fail=True)
        await transaction(step("compound.delete", id=b["id"]), step("compound.delete", id=a["id"]))
        graph_row, = await transaction(step("graph.create", family="20000", name="提取用图", folderId="2"))
        graph = dict(family="20000", id=graph_row["id"])
        await transaction(step("node.instantiate", **graph, nodeId="1", definitionKeyBase64=builtin(92)),
                          step("node.instantiate", **graph, nodeId="2", definitionKeyBase64=builtin(69)),
                          step("edge.link", **graph, **{"from": dict(nodeId="1", kind=2, index=0),
                                                       "to": dict(nodeId="2", kind=1, index=0)}),
                          step("edge.link", **graph, **{"from": dict(nodeId="1", kind=4, index=0),
                                                       "to": dict(nodeId="2", kind=3, index=0)}))
        await transaction(step("compound.extract", **graph, name="不允许的事件", nodeIds=["1"]), fail=True)
        extract = step("compound.extract", **graph, name="测试封装", nodeIds=["2"])
        await transaction(extract, preview=True)
        result, = await transaction(extract)
        definition = result["id"]
        assert result["portCount"] == 2
        selected = await read("compound.get", id=definition)
        implementation = dict(family="20000", id=selected["implementationId"])
        # Add a second input and reorder it with the first one, carrying stable versions.
        # The caller pin must move to slot 1, then back to 0 without losing its data link.
        original_pins = selected["pins"]
        extra = dict(kind=3, name="备用", targets=[dict(nodeId="3", index=0)])
        await transaction(step("node.instantiate", **implementation, nodeId="3", definitionKeyBase64=builtin(69)),
                          step("compound.edit", id=definition, pins=original_pins + [extra]))
        complete = await read("compound.get", id=definition)
        await transaction(step("compound.edit", id=definition, pins=complete["pins"][::-1]))
        _, parent_row = Snapshot(pipe_call(sid, "snapshot")).graph(graph["family"], graph["id"])
        call, = [n for n in values(only(parent_row, 1), 3) if str(num(n, 1)) == result["callNodeId"]]
        data_pin, = [p for p in values(call, 4) if num(only(p, 1), 1) == 3]
        assert num(only(data_pin, 1), 2) == 1 and num(only(data_pin, 5), 1) == 1
        await transaction(step("compound.edit", id=definition, pins=original_pins),
                          step("node.remove", **implementation, nodeId="3"))
        await transaction(step("compound.edit", id=definition, name="调用中改名"),
                          step("graph.properties.set", **graph, name="提取后图名"))
        assert (await read("graph.properties.get", **graph))["name"] == "提取后图名"
        await transaction(step("compound.delete", id=definition), fail=True)
        await transaction(step("compound.edit", id=definition, pins=[]), fail=True)
    with host(exe, target) as sid:
        saved = await read("compound.get", id=definition)
        assert saved["name"] == "调用中改名" and saved["nodeCount"] == 1
        assert {pin["kind"] for pin in saved["pins"]} == {1, 3}
        used = (await read("compound.references", id=definition))["callers"]
        assert len(used) == 1 and used[0]["nodeId"] == result["callNodeId"]
        view = Snapshot(pipe_call(sid, "snapshot"))
        _, row = view.graph(graph["family"], graph["id"])
        links = {(str(num(node, 1)), str(num(link, 1)), num(only(pin, 1), 1))
                 for node in values(only(row, 1), 3) for pin in values(node, 4) for link in values(pin, 5)}
        assert links == {("1", result["callNodeId"], 2), (result["callNodeId"], "1", 3)}
        # Simulate a full, already queued WPF 1014 after a successful MCP rename.
        # The very first echo must not roll back changes issued before it was received.
        peer = EditorPeer(sid)
        try:
            section = only(target.read_bytes()[20:-4], 10)
            stale = b"".join(message(field, message(2, r)) for field, slot in ((3, 2), (4, 3), (6, 4))
                             for r in values(section, slot))
            await transaction(step("compound.edit", id=definition, name="首帧前修改"),
                              step("node.instantiate", **implementation, nodeId="4", definitionKeyBase64=builtin(69)))
            before = digest(target)
            for _ in range(2):
                peer.send(1014, stale)
                peer.read(1015)
                assert digest(target) == before
            # A genuine WPF edit from the earlier view must merge into the MCP-renamed row.
            native = next(only(r, 1) for r in values(section, 2)
                          if str(num(only(only(only(r, 1), 4), 1), 5)) == definition)
            assert not values(native, 201)
            def send_definition(data):
                peer.send(1014, message(3, message(2, message(1, data))))
                peer.read(1015)
            send_definition(native + message(201, "界面说明".encode()))
            merged = await read("compound.get", id=definition)
            assert merged["name"] == "首帧前修改" and merged["description"] == "界面说明" and merged["nodeCount"] == 2
            send_definition(native)  # Native undo of the description only.
            assert digest(target) == before
            await transaction(step("node.remove", **graph, nodeId=result["callNodeId"]),
                              step("compound.delete", id=definition))
            deleted = digest(target)
            peer.send(1014, stale)
            peer.read(1015)
            assert digest(target) == deleted
        finally:
            peer.close()
        assert (await read("compound.list"))["compounds"] == existing
    assert digest(source) == original
    print(source.name, "compound, virtual ports, filter, rollback, references and restart passed",
          {"originalDefinitions": len(existing), "filterChecked": bool(filters)})


async def main(args):
    with tempfile.TemporaryDirectory(prefix="compound-mcp-") as tmp:
        code = "import sys,runpy;sys.path.insert(0,sys.argv.pop(1));runpy.run_module('server',run_name='__main__')"
        params = StdioServerParameters(command=sys.executable, args=["-B", "-X", "utf8", "-c", code, str(HERE)],
                                       env={"LOCALAPPDATA": tmp, "TEMP": tmp, "TMP": tmp})
        async with Client(params, mode="2026-07-28", read_timeout_seconds=180) as client:
            await exercise(client, args.level, args.exe.resolve(), Path(tmp))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level", type=Path)
    parser.add_argument("--exe", type=Path, default=HERE.parent / "原生路径还原-CSharp/bin/r3.21/NativeSession.exe")
    asyncio.run(main(parser.parse_args()))
