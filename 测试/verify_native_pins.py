"""Round trip 7.3 constants and native generic variants through a disposable MCP host."""
import asyncio
import hashlib
import json
from pathlib import Path
import struct
import sys
import tempfile
import uuid

from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

ROOT = Path(__file__).resolve().parents[1]
MCP = ROOT / "TCP平台/MCP"
sys.path.insert(0, str(MCP))
from 验证信号编辑 import host
from editor_host import num, encode, only, values
from archive import number as n, message as m

INDEX = json.loads((ROOT / "数据/编辑器补充/node_defs.json").read_bytes())


def level():
    graphs = b""
    for family in (20000, 20002, 20010):
        key = n(1, 10000) + n(2, family) + n(3, 21001) + n(5, family)
        graphs += m(1, m(1, m(1, key) + m(2, b"Test")))
    root = n(1, 123) + m(10, graphs)
    return struct.pack(">5I", len(root)+20, 1, 0, 0, len(root)) + root + bytes(4)


def record(path, target):
    rows = values(only(path.read_bytes()[20:-4], 10), 1)
    graph, = (only(r, 1) for r in rows if str(num(only(only(r, 1), 1), 2)) == target["family"])
    node, = (r for r in values(graph, 3) if str(num(r, 1)) == target["nodeId"])
    return node


def pin(node, kind, slot):
    return next(p for p in values(node, 4) if (num(only(p, 1), 1), num(only(p, 1), 2)) == (kind, slot))


async def test(exe, temp):
    path = temp / "123.gil"
    path.write_bytes(level())
    params = StdioServerParameters(command=sys.executable, args=["-B", "-I", "-X", "utf8", str(MCP / "server.py")],
                                   env={"LOCALAPPDATA": str(temp), "TEMP": str(temp), "TMP": str(temp)})
    async with Client(params, mode="2026-07-28", read_timeout_seconds=90) as client:
        async def op(operation, target, *, fail=False, **kwargs):
            before = path.read_bytes()
            request = dict(session=sid, operation=operation, arguments=dict(target, **kwargs),
                           expectedRevision=hashlib.sha256(before).hexdigest(), requestId=uuid.uuid4().hex)
            result = await client.call_tool("editor_invoke", request)
            content = result.structured_content
            assert result.is_error == fail and content, (operation, target, content)
            if fail:
                assert before == path.read_bytes()
                return
            return content["data"]

        async def expect(target, index, value):
            rows = (await op("pin.list", target))["items"]
            port, = (p for p in rows if p["kind"] == 3 and p["declaredIndex"] == index)
            assert port.get("value") == value and ("value" in port) == (value is not None), port
            return port

        async def create(family, node, definition, **kwargs):
            spec = INDEX[str(definition)]
            base = 20002 if family in (20002, 20010) and 20002 in spec["families"] else spec["families"][0]
            key = spec["nativeKeys"][spec["families"].index(base)]
            target = dict(family=str(family), id=str(family), nodeId=str(node))
            await op("node.instantiate", target, definitionKeyBase64=encode(bytes.fromhex(key)), **kwargs)
            return target

        with host(exe, path) as sid:
            await create(20000, 1, 200289, fail=True)
            await create(20010, 1, 837, fail=True)
            veh = await create(20010, 1, 200289)
            assert num(only(record(path, veh), 3), 5) == 2000
            extra = only(pin(record(path, veh), 5, 0), 6)
            assert num(extra, 1) == 5 and num(extra, 2) == 1 and num(only(extra, 100), 1) == 200289
            data = await op("pin.list", veh)
            inputs = [p for p in data["items"] if p["kind"] == 3]
            assert [p["index"] for p in inputs] == list(range(8))
            assert [p["declaredIndex"] for p in inputs] == list(range(1, 9))
            assert [p["type"] for p in inputs] == ["1"] + ["7"] * 7
            await op("pin.add", veh, kind=3, index=0, fail=True)
            await op("pin.add", veh, kind=3, index=2)
            await op("pin.set", veh, index=1, value=3.0, fail=True)
            await op("pin.set", veh, index=2, value=1, valueType="float")
            await expect(veh, 2, 1.0)
            literal = only(pin(record(path, veh), 3, 1), 3)
            assert encode(literal) == "CAQQASIHCAKqBgIQB8IGBQ0AAIA/", literal.hex()
            await op("pin.set", veh, pinKeyBase64=inputs[1]["pinKeyBase64"], valueBase64=encode(literal))
            await op("pin.set", veh, index=2, value="bad", fail=True)
            await op("pin.set", veh, index=2, value=1e90, fail=True)
            await op("pin.set", veh, index=2, value=0.0)
            reset = await expect(veh, 2, 0.0)
            await op("pin.reset", veh, pinKeyBase64=reset["pinKeyBase64"])
            await expect(veh, 2, None)
            motor = await create(20000, 2, 837)
            assert [p["index"] for p in (await op("pin.list", motor))["declared"] if p["kind"] == 3] == [0, 1]
            for fam, definition, index, kind, code in ((20000, 1, 0, 1, 6), (20002, 200016, 1, 2, 9)):
                text = await create(fam, 3, definition)
                await op("pin.set", text, index=index, value="中文\nMCP")
                await expect(text, index, "中文\nMCP")
                stored = only(pin(record(path, text), 3, index), 3)
                assert only(only(stored, 105), 1).decode() == "中文\nMCP"
                assert num(only(stored, 4), 1) == kind and num(only(only(stored, 4), 99+kind), kind) == code
                await op("pin.set", text, index=index, value="")
                await expect(text, index, "")
            for fam, definition, index in ((20000, 2, 0), (20002, 200056, 1)):
                flag = await create(fam, 4, definition)
                for b in (True, False):
                    await op("pin.set", flag, index=index, value=b)
                    stored = only(pin(record(path, flag), 3, 0), 3)
                    await expect(flag, index, b)
                    assert num(only(stored, 106), 1) == int(b) and num(stored, 2) == 1
            for node, t, value, base, code in ((5, "int", -8, 204, 3), (6, "float", 1.25, 205, 5)):
                target = await create(20000, node, 204)
                await op("pin.set", target, index=0, value=value)
                await expect(target, 0, value)
                await expect(target, 1, None)
                row = record(path, target)
                assert num(only(row, 3), 5) == base
                for kind, slot in ((3, 0), (3, 1), (4, 0)):
                    saved = pin(row, kind, slot)
                    assert num(saved, 4) == code
                    generic = only(only(saved, 3), 110)
                    assert num(generic, 1) == base-204
                    inner = only(generic, 2)
                    if (kind, slot) == (3, 0):
                        if t == "int":
                            assert num(only(inner, 102), 1) == (1 << 64) + value
                        else:
                            assert struct.unpack("<f", only(only(inner, 104), 1))[0] == value
                await op("pin.set", target, index=1, value=1.5 if node == 5 else -2,
                         valueType="float" if node == 5 else "int", fail=True)
            await create(20000, 9, 204, valueType="string", fail=True)
            integer = await create(20000, 9, 204, valueType="int")
            for value in (-2147483648, 0, 2147483647):
                await op("pin.set", integer, index=0, value=value)
                await expect(integer, 0, value)
            await op("pin.set", integer, index=0, value=2147483648, fail=True)
            source = await create(20000, 7, 204, valueType="float")
            dest = await create(20000, 8, 204)
            await op("edge.link", {"family":"20000","id":"20000"},
                     **{"from":{"nodeId":"7","kind":4,"index":0}, "to":{"nodeId":"8","kind":3,"index":0}})
            await op("pin.set", dest, index=0, value=2, fail=True)
            assert num(only(record(path, dest), 3), 5) == 205
            await op("pin.set", source, index=1, value=5, valueType="int", fail=True)
        with host(exe, path) as sid:
            pins = (await op("pin.list", dest))["items"]
            assert next(p for p in pins if p["kind"] == 4)["valueType"] == "float"
    print("PASS: typed pins, private GIL, node families, native variants, edges, reload")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as folder:
        asyncio.run(test(Path(sys.argv[1]).resolve(strict=True), Path(folder)))
