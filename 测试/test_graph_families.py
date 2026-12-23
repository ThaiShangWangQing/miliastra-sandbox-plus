"""Windows integration checks using synthetic levels only.

Run dotnet run --project 测试/GraphRegistry -- <BeyondEditor.dll> <registry.json>
then python -B 测试/test_graph_families.py <NativeSession.exe> --registry <registry.json>.
Use a Python interpreter with the project's MCP dependencies.
"""
import argparse
import asyncio
from contextlib import closing
import json
from pathlib import Path
import struct
import sys
import tempfile
from uuid import uuid4

MCP = Path(__file__).resolve().parents[1] / "TCP平台/MCP"


def container(root):
    return struct.pack(">5I", len(root)+20, 1, 0, 0, len(root)) + root + bytes(4)


async def check(exe, registry, root):
    sys.path.insert(0, str(MCP))
    from mcp.client import Client
    from mcp.client.stdio import StdioServerParameters
    from 验证信号编辑 import digest, EditorPeer, host
    from editor_host import num, only, values
    from archive import GRAPH_REGISTRY, message as msg, number as n

    if registry:
        assert json.loads(registry.read_bytes()) == {str(k):list(v) for k,v in GRAPH_REGISTRY.items()}
    assert set(GRAPH_REGISTRY) == set(range(20000, 20011))
    path = root / "123/Beyond_Local_Save_Level/777/777.gil"
    path.parent.mkdir(parents=True)
    assets = root / "Beyond_Local_Export"
    vehicle = dict(family="20010", id="1082130436")
    title = "操控技能测试"

    def key(domain, family, kind, identifier):
        return n(1, domain) + n(2, family) + n(3, kind) + n(5, identifier)

    # Deliberately reuse a 20002 base instruction inside a 20010 graph.
    node = n(1, 1) + msg(2, key(10001, 20002, 22000, 200042)) + msg(3, key(10001, 20002, 22000, 2001))
    header = key(10000, 20010, 21001, int(vehicle["id"]))
    def graph(name):
        return msg(1, msg(1, header) + msg(2, name.encode()) + msg(3, node))

    def directory(category, page, identifier):
        leaf = msg(5, n(1, page) + n(2, identifier))
        return msg(1, n(1, category) + msg(2, msg(1,b"root") + n(3,1)) + msg(3, n(3,2) + leaf))

    def update(peer, family):
        payload = peer.read(1017)
        doc, = [d for g in values(payload,1) for d in values(g,3) if values(d,20)]
        asset = only(doc,1)
        kind = (5,0) if GRAPH_REGISTRY[family][3] == 20000 else (1,3)
        assert (num(asset,2),num(asset,3)) == kind
        record = only(only(doc,20),1)
        graph_key = only(only(record,1),1)
        assert num(graph_key,2) == family and num(graph_key,5) == num(asset,4)
        return record

    def tree(peer, category):
        row = only(peer.read(1010),1)
        assert num(row,1) == category
        return row

    def rpc(peer, seq, method, *args):
        packet = n(1,seq) + msg(2,b"beyondInstructionGraphService") + msg(3,method.encode())
        peer.send(1018, packet + b"".join(msg(4,a) for a in args))

    def ack(peer, seq):
        result = peer.read(1019)
        assert num(result,1) == seq and num(result,2) == 1

    # The native host observes the same revision checks and filtering as in a WPF session.
    params = StdioServerParameters(command=sys.executable, args=["-I", "-X", "utf8", "-B", str(MCP/"server.py")],
        env={"LOCALAPPDATA":str(root), "TEMP":str(root), "TMP":str(root)})
    async with Client(params, mode="2026-07-28", read_timeout_seconds=90) as client:
        async def call(tool, fail=False, **kwargs):
            result = await client.call_tool(tool, dict(session=sid, **kwargs))
            assert result.is_error == fail, (tool, kwargs, result.structured_content)
            return result.structured_content["error" if fail else "data"]

        async def invoke(op, fail=False, **args):
            return await call("editor_invoke", fail=fail, operation=op, arguments=args,
                              expectedRevision=digest(path), requestId=uuid4().hex)

        async def graph_get(target):
            return await call("editor_graph_get", graph=target)

        # Existing 67/7400 entry and graph must resolve even with a different node family.
        path.write_bytes(container(n(1,777) + msg(6,directory(67,7400,1082130436)) + msg(10,msg(1,graph(title)))))
        with host(exe, path) as sid, closing(EditorPeer(sid)) as peer:
            assert (await invoke("graph.families"))["total"] == len(GRAPH_REGISTRY)
            item, = (await invoke("folder.contents", category="67", id="2"))["items"]
            assert item["type"] == "graph" and item["family"] == "20010" and item["name"] == title
            resource, = (await call("editor_resources", category="67", folderId="2",family="20010"))["items"]
            assert resource["key"]["id"] == vehicle["id"] and resource["name"] == title
            assert (await graph_get(vehicle))["name"] == title
            assert (await invoke("graph.diagnostics"))["total"] == 0
            before = digest(path)
            await invoke("resource.move", category="67", page="7400", id=vehicle["id"], folderId="2")
            assert digest(path) == before

            # 1014 WPF save -> 1015, then read back through MCP without re-opening.
            peer.send(1014, msg(1, msg(2, graph("TCP"))))
            peer.read(1015)
            assert (await graph_get(vehicle))["name"] == "TCP"
            await invoke("graph.rename", **vehicle, name="MCP")
            changed = update(peer,20010)
            assert only(only(changed,1),2) == b"MCP"
            assert only(only(changed,1),3) == node
            folder = (await invoke("folder.create", category="67", parentId="1", name="移动测试"))["results"][0]["id"]
            tree(peer,67)
            await invoke("graph.move", **vehicle, folderId=folder)
            tree(peer,67)
            assert (await invoke("folder.contents",category="67",id=folder))["items"][0]["name"] == "MCP"
            await invoke("graph.duplicate", **vehicle, folderId=folder, name="副本")
            copy = num(only(only(update(peer,20010),1),1),5)
            tree(peer,67)
            await invoke("graph.delete", family="20010", id=str(copy))
            peer.read(1017)
            tree(peer,67)
            await call("editor_graph_get", fail=True, graph=dict(family="20010",id=str(copy)))

            for family,(category,page,gia,base) in GRAPH_REGISTRY.items():
                if family == 20010:
                    target = vehicle
                else:
                    created = await invoke("graph.create",family=str(family),name=f"family-{family}",folderId="2")
                    target = {"family":str(family),"id":created["results"][0]["id"]}
                    update(peer,family)
                    tree(peer,category)
                row = await graph_get(target)
                for ext in ("json","gia"):
                    out = assets / f"test{family}.{ext}"
                    export = await invoke("graph.export", **target, destination=str(out))
                    assert export["sha256"] == digest(out)
                    if ext == "json":
                        body = json.loads(out.read_bytes())
                        assert body["family"] == family and body["name"] == row["name"]
                    else:
                        doc = only(out.read_bytes()[20:-4],1)
                        assert num(doc,5) == gia
                        assert num(only(doc,1),2) == (5 if base == 20000 else 1)
            assert (await invoke("graph.diagnostics"))["total"] == 0

        with host(exe,path) as sid:
            assert (await graph_get(vehicle))["name"] == "MCP"

        # Exercise the WPF create/modify/move/delete path, including an initially absent category.
        path.write_bytes(container(n(1,777)))
        with host(exe,path) as sid, closing(EditorPeer(sid)) as peer:
            fresh = n(1,10000) + n(2,20010) + n(3,21001)
            rpc(peer,1,"create",msg(17,msg(1,msg(1,fresh)+msg(2,b"new"))),n(12,2))
            created = update(peer,20010)
            rid = num(only(only(created,1),1),5)
            assert rid == 0x40800001
            tree(peer,67)
            ack(peer,1)
            rpc(peer,2,"modifyname",n(16,20010),n(12,rid),msg(15,b"renamed"))
            assert only(only(update(peer,20010),1),2) == b"renamed"
            ack(peer,2)
            peer.send(1011,n(1,67)+n(2,1)+n(3,7400)+n(4,rid)+n(5,3))
            assert num(peer.read(1011),4) == rid
            item, = (await invoke("folder.contents",category="67",id="1"))["items"]
            assert item["name"] == "renamed"
            rpc(peer,3,"delete",n(16,20010),n(12,rid))
            peer.read(1017)
            tree(peer,67)
            ack(peer,3)
            assert (await invoke("folder.contents",category="67",id="1"))["total"] == 0
        # Import the three newly registered families into a different, empty save.
        path.write_bytes(container(n(1,777) + msg(10,b"")))
        with host(exe,path) as sid, closing(EditorPeer(sid)) as peer:
            catalog = await invoke("asset.catalog")
            for family in (20004,20006,20010):
                category,page,_,_ = GRAPH_REGISTRY[family]
                ref, = [f for f in catalog["files"] if f["name"] == f"test{family}.gia"]
                imported = await call("editor_asset_import", package=ref["uri"], catalogRevision=catalog["catalogRevision"],
                                      requestId=uuid4().hex, expectedRevision=digest(path))
                assert imported["addedGraphs"] == 1 and imported["uiSync"] == "sent", imported
                record = update(peer,family)
                tree(peer,category)
                leaf, = (await invoke("folder.contents",category=str(category),id="2"))["items"]
                assert leaf["page"] == str(page) and leaf["family"] == str(family)
                target = {"family":str(family),"id":leaf["id"]}
                data = await graph_get(target)
                assert data["name"] == ("MCP" if family == 20010 else f"family-{family}")
                if family == 20010:
                    assert only(only(record,1),3) == node and data["total"] == 1
            assert (await invoke("graph.diagnostics"))["total"] == 0

        # Missing reference is repairable. Never fabricate a document for a dangling leaf.
        path.write_bytes(container(n(1,777) + msg(10,msg(1,graph(title)))))
        with host(exe,path) as sid:
            assert (await invoke("graph.diagnostics"))["counts"]["MISSING_REFERENCE"] == 1
            await invoke("graph.move",**vehicle,folderId="2")
            assert (await invoke("graph.diagnostics"))["total"] == 0
        path.write_bytes(container(n(1,777) + msg(6,directory(67,7400,1082130433)) + msg(10,b"")))
        with host(exe,path) as sid:
            before = digest(path)
            assert (await invoke("graph.diagnostics"))["counts"]["MISSING_DOCUMENT"] == 1
            await invoke("resource.move",fail=True,category="67",page="7400",id="1082130433",folderId="2")
            assert digest(path) == before
            fresh = await invoke("graph.create",family="20010",name="新图",folderId="2")
            assert fresh["results"][0]["id"] != "1082130433"
            assert (await invoke("graph.diagnostics"))["counts"]["MISSING_DOCUMENT"] == 1
        path.write_bytes(container(n(1,777) + msg(6,directory(14,2200,1082130436)) + msg(10,msg(1,graph(title)))))
        with host(exe,path) as sid:
            before = digest(path)
            assert (await invoke("graph.diagnostics"))["counts"]["FAMILY_MISMATCH"] == 1
            await invoke("graph.move",fail=True,**vehicle,folderId="2")
            assert digest(path) == before
    print("PASS: 11 family bindings, exports, 20010 MCP/TCP sync, import, reopen and orphan guards")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host",type=Path)
    parser.add_argument("--registry",type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="graph-family-") as tmp:
        asyncio.run(check(args.host.resolve(strict=True),args.registry,Path(tmp)))
