"""Use a real offline WPF and the public MCP client. Only temporary copies are edited."""
import argparse
import asyncio
from hashlib import sha256
from pathlib import Path
import shutil
import sys
import tempfile
import uuid
import winreg

from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE = Path(__file__).resolve().parent


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


async def check(client, args, root):
    source = args.level.resolve(strict=True)
    dest = root / "123456" / "Beyond_Local_Save_Level" / source.stem / source.name
    dest.parent.mkdir(parents=True)
    initial = digest(source)
    shutil.copyfile(source, dest)
    graph = dict(family=args.family, id=args.graph)
    targets = [graph]
    if args.compound:
        targets.append(dict(family="20000", id=args.compound, compound=True))
    marker = "MCP-" + uuid.uuid4().hex[:8]

    async def call(name, **arguments):
        response = await client.call_tool(name, arguments)
        if response.is_error:
            raise AssertionError((name, arguments.get("operation"), response.structured_content))
        return response.structured_content

    async def invoke(operation, **arguments):
        # WPF may finish a background save between the preceding action and the next
        # request. Only retry explicit pre-dispatch conflicts on this private copy.
        for attempt in range(4):
            current = await call("editor_attach", instance=session)
            assert Path(current["data"]["levelPath"]) == dest
            result = await client.call_tool("editor_invoke", dict(session=session,
                expectedRevision=current["revision"], operation=operation, arguments=arguments,
                requestId=uuid.uuid4().hex))
            if not result.is_error:
                result = result.structured_content
                break
            if result.structured_content["error"]["code"] != "REVISION_CONFLICT" or attempt == 3:
                raise AssertionError((operation, result.structured_content))
            await asyncio.sleep(.4)
        data = result["data"]
        if arguments.get("save") or operation == "graph.save":
            assert data["saved"] and data["verifiedLevelSha256"] == digest(dest) == result["revision"], data
        print(operation, data.get("saved", ""), flush=True)
        return data

    async def close():
        await call("editor_close", session=session, requestId=uuid.uuid4().hex)
        for _ in range(60):
            await asyncio.sleep(.5)
            if not any(row["instance"] == session for row in (await call("editor_sessions"))["data"]["sessions"]):
                return
        raise RuntimeError("测试副本的编辑器尚未退出")

    for reopening in (False, True):
        opened = await call("editor_open", levelPath=str(dest), openWpf=True, requestId=uuid.uuid4().hex)
        session = opened["session"]
        try:
            info = (await call("editor_attach", instance=session))["data"]
            assert Path(info["levelPath"]) == dest and info["connections"] and info["wpfRegistered"]
            assert (await call("editor_describe", session=session, operation="ui.open"))["data"]["available"]
            await asyncio.sleep(1)
            if reopening:
                for target in targets:
                    notes = (await invoke("graph.comment.list", **target))["comments"]
                    restored = next(n for n in notes if n["text"] == marker)
                    assert restored["runs"][0]["bold"] and restored["width"] == 280, restored
                    await invoke("graph.comment.delete", **target, commentId=restored["commentId"], save=True)
                    assert all(n["text"] != marker for n in (await invoke("graph.comment.list", **target))["comments"])
                await invoke("backup.restore", id=backup, preview=True)
                restored = await invoke("backup.restore", id=backup)
                assert restored["committed"] and digest(dest) == initial
                print("restored", restored["uiSync"], flush=True)
                for resource in ("serverGraphs", "clientGraphs", "clientScripts", "nodeManager",
                                 "logs", "loadMonitor", "signals"):
                    opened = await invoke("ui.open", resource=resource)
                    assert opened["invoked"] and opened["resource"] == resource
                continue
            backup = (await invoke("backup.create", label="WPF 画布联调前"))["id"]
            assert (await invoke("ui.open", **graph))["nodeCount"]
            assert (await invoke("ui.locate", **graph, nodeId=args.node))["nodeId"] == args.node
            report = await invoke("validation.open", limit=2)
            assert report["total"] >= 2
            page = await invoke("validation.get", category="risk", offset=0, limit=2)
            assert len(page["results"]) <= 2
            await invoke("validation.refresh", limit=1)
            await invoke("validation.jump", **graph, nodeId=args.node)
            await invoke("validation.close")
            await invoke("graph.layout", **graph, nodeIds=[args.node], save=True)
            png = root / "export.png"
            exported = await invoke("graph.export", **graph, destination=str(png))
            assert png.read_bytes()[:8] == b"\x89PNG\r\n\x1a\n" and digest(png) == exported["sha256"]
            for target in targets:
                note = await invoke("graph.comment.create", **target, x=-4321, y=-1234, text=marker + "-old")
                await invoke("graph.comment.update", **target, commentId=note["commentId"],
                             runs=[dict(text=marker, bold=True, color="#5588EE")], width=280, height=100)
                assert (await invoke("graph.undo", **target))["changed"]
                assert (await invoke("graph.redo", **target))["changed"]
                await invoke("graph.save", **target)
            assert digest(dest) != initial
        finally:
            await close()
    assert digest(dest) == initial, "退出编辑器后关卡副本与还原时的修订不同"
    assert digest(source) == initial
    print("WPF 保存、重开、富文本、校验跳转、导出、还原与原件哈希核对通过")


class _TestCalls:
    """Track the last dynamic WPF port for a private test project only."""
    def __init__(self, client, directory):
        self.client, self.directory, self.port = client, directory.resolve(), None

    async def call_tool(self, name, arguments, **options):
        result = await self.client.call_tool(name, arguments, **options)
        if name == "editor_open" and arguments.get("openWpf", True) and not result.is_error:
            row = result.structured_content["data"]
            if Path(row["levelPath"]).resolve().is_relative_to(self.directory):
                self.port = int(row["port"])
        return result

    def __getattr__(self, name):
        return getattr(self.client, name)


async def main(args, runner=check):
    params = StdioServerParameters(command=sys.executable, args=["-I", "-B", "-X", "utf8", str(HERE/"server.py")])
    key = r"Software\miHoYo\BeyondAssistEditor"
    prop = "port_h2088097884"
    with winreg.CreateKey(winreg.HKEY_CURRENT_USER, key) as settings:
        try:
            old = winreg.QueryValueEx(settings, prop)
        except FileNotFoundError:
            old = None
        calls = None
        try:
            with tempfile.TemporaryDirectory(prefix="offline-wpf-mcp-") as temp:
                async with Client(params, mode="2026-07-28", read_timeout_seconds=180) as client:
                    calls = _TestCalls(client, Path(temp))
                    await runner(calls, args, Path(temp))
        finally:
            try:
                if calls and calls.port and winreg.QueryValueEx(settings, prop)[0] == calls.port:
                    if old is None:
                        winreg.DeleteValue(settings, prop)
                    elif old[0] != calls.port:
                        winreg.SetValueEx(settings, prop, 0, old[1], old[0])
            except FileNotFoundError:
                pass


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level", type=Path)
    parser.add_argument("--family", default="20000")
    parser.add_argument("--graph", required=True, help="普通图编号")
    parser.add_argument("--node", required=True, help="该图内的节点编号")
    parser.add_argument("--compound", help="可选的复合节点定义编号")
    asyncio.run(main(parser.parse_args()))
