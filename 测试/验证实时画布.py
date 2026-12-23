"""Windows integration check using a deployed editor, the public MCP client and a disposable level."""
import argparse
import asyncio
import base64
import hashlib
import json
from pathlib import Path
import shutil
import struct
import sys
import uuid

repo = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(repo/"TCP平台/MCP"))
import 验证WPF画布 as harness
from archive import only, values


def uid():
    return uuid.uuid4().hex


async def run(client, args, tmp):
    original = args.level.resolve(strict=True)
    original_hash = harness.digest(original)
    path = tmp/"123456"/"Beyond_Local_Save_Level"/original.stem/original.name
    path.parent.mkdir(parents=True)
    shutil.copyfile(original, path)
    defs = json.loads((args.bundle/"数据/编辑器补充/node_defs.json").read_bytes())

    async def call(name, **kw):
        response = await client.call_tool(name,kw)
        if response.is_error:
            raise AssertionError((name,kw.get("operation"),response.structured_content))
        return response.structured_content

    async def op(name, write=False, **kw):
        for attempt in range(4):
            ctx = {}
            if write:
                current = await call("editor_attach",instance=sid)
                assert Path(current["data"]["levelPath"]) == path
                ctx.update(expectedRevision=current["revision"],requestId=uid())
            r=await client.call_tool("editor_invoke",dict(session=sid,operation=name,arguments=kw,**ctx))
            if not r.is_error:
                return r.structured_content["data"]
            if attempt==3 or r.structured_content["error"]["code"]!="REVISION_CONFLICT":
                raise AssertionError((name,r.structured_content))
            await asyncio.sleep(.35)

    async def close():
        await call("editor_close",session=sid,requestId=uid())
        for _ in range(90):
            await asyncio.sleep(.4)
            if all(r["instance"]!=sid for r in (await call("editor_sessions"))["data"]["sessions"]):
                return
        raise RuntimeError("关卡副本未关闭")

    def key(node,base):
        d=defs[str(node)]
        return base64.b64encode(bytes.fromhex(d["nativeKeys"][d["families"].index(base)])).decode()

    targets = []
    session = await call("editor_open",levelPath=str(path),openWpf=False,requestId=uid())
    sid = session["session"]
    try:
        for action in ["graph.current","graph.capture","graph.introspect"]:
            entry=(await call("editor_describe",session=sid,operation=action))["data"]
            assert not entry["available"] and entry["requiresWpf"]
        for family,base,nodes in [(20004,20000,[92,204,1]),(20006,20001,[200016]),(20010,20002,[200042,200289,200016])]:
            graph=dict(family=str(family))
            changes=[dict(operation="graph.create",arguments=dict(**graph,folderId="2",name="回归"+str(family)),bindResultAs="new")]
            for i,node in enumerate(nodes,1):
                target=dict(**graph,id={"$ref":"new.id"},nodeId=str(i))
                changes.append(dict(operation="node.instantiate",arguments=dict(**target,definitionKeyBase64=key(node,base))))
                changes.append(dict(operation="node.move",arguments=dict(**target,position=dict(x=400*i,y=150))))
                if node in (200289,200016,204,1):
                    index,kind,data={200289:(2,"float",1.25),200016:(1,"string","测试文本"),
                                     204:(0,"float",2.5),1:(0,"string","服务端文本")}[node]
                    changes.append(dict(operation="pin.set",arguments=dict(**target,kind=3,index=index,valueType=kind,value=data)))
            result=await call("editor_transaction",session=sid,expectedRevision=harness.digest(path),requestId=uid(),changes=changes)
            graph["id"]=result["data"]["results"][0]["id"]
            targets.append((graph,nodes))
            print("created",graph,flush=True)
        session=await call("editor_open",levelPath=str(path),openWpf=True,requestId=uid())
        assert session["session"]==sid and session["data"]["reused"] and session["data"]["wpfRegistered"]
        print("reused",sid,flush=True)
        await asyncio.sleep(1.5)
        for action in ["graph.current","graph.capture","graph.introspect"]:
            entry=(await call("editor_describe",session=sid,operation=action))["data"]
            assert entry["available"] and entry["requiresWpf"]
        for graph,expected in targets:
            opened=await op("ui.open",True,**graph)
            print("opened",opened,flush=True)
            current=await op("graph.current")
            assert all(current[k]==v for k,v in graph.items()),current
            assert current["nodeCount"]==len(expected)
            canvas=current["canvas"]
            visible=(await op("ui.canvas.get"))["canvases"]
            assert any(row["canvas"]==canvas and row["id"]==graph["id"] for row in visible)
            info=await op("graph.introspect",canvas=canvas,limit=1)
            assert info["total"]==len(expected) and len(info["nodes"])==1
            all_nodes=(await op("graph.introspect",**graph))["nodes"]
            print("introspect",[(n["id"],n["definition"],len(n["pins"])) for n in all_nodes],flush=True)
            assert [int(r["definition"]["id"]) for r in all_nodes]==expected
            for record,node in zip(all_nodes,expected):
                if node not in (200289,200016,204,1):
                    continue
                idx={200289:2,200016:1,204:0,1:0}[node]
                pin,=[p for p in record["pins"] if p["kind"]==3 and p["declaredIndex"]==idx]
                raw_value=base64.b64decode(pin["valueBase64"])
                if node==204:
                    raw_value=only(only(raw_value,110),2)
                if node in (204,200289):
                    assert struct.unpack("<f",only(only(raw_value,104),1))[0]==(2.5 if node==204 else 1.25)
                else:
                    assert only(only(raw_value,105),1).decode()==("测试文本" if node==200016 else "服务端文本")
                print("WPF pin verified",node,pin["slotIndex"],pin["declaredIndex"],flush=True)
            if len(expected)>1:
                assert info["nextOffset"]==1
                subset=await op("graph.introspect",nodeIds=["2"])
                assert [n["id"] for n in subset["nodes"]]==["2"]
            capture=await op("graph.capture",canvas=canvas)
            raw=base64.b64decode(capture["nativeGraphBase64"])
            assert hashlib.sha256(raw).hexdigest()==capture["sha256"] and len(values(raw,3))==len(expected)
            if graph["family"]=="20010":
                png=tmp/"vehicle.png"
                image=await op("graph.capture",True,destination=str(png))
                assert png.read_bytes().startswith(b"\x89PNG") and harness.digest(png)==image["sha256"]
                await op("graph.comment.create",True,**graph,text="未保存的注释",x=-30,y=-15)
                dirty=await op("graph.capture",**graph)
                assert "未保存的注释".encode() in base64.b64decode(dirty["nativeGraphBase64"])
            result=await op("graph.save",True,**graph)
            assert result["saved"],result
            print("saved",graph["family"],flush=True)
    finally:
        await close()
        assert harness.digest(original)==original_hash
    sid=(await call("editor_open",levelPath=str(path),openWpf=False,requestId=uid()))["session"]
    try:
        for graph,nodes in targets:
            stored=(await call("editor_graph_get",session=sid,graph=graph))["data"]
            assert len(stored["items"])==len(nodes)
            for i,node in enumerate(nodes,1):
                if node in (200289,200016,204,1):
                    pins=(await op("pin.list",**graph,nodeId=str(i)))["items"]
                    idx,value={200289:(2,1.25),200016:(1,"测试文本"),204:(0,2.5),1:(0,"服务端文本")}[node]
                    pin,=[p for p in pins if p["kind"]==3 and p["declaredIndex"]==idx]
                    assert pin.get("value")==value,pin
            if graph["family"]=="20010":
                assert "未保存的注释".encode() in path.read_bytes()
        print("PASS: canvas identity, live pins, PNG, unsaved capture, save and reopen",flush=True)
    finally:
        await close()
        assert harness.digest(original)==original_hash


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level",type=Path)
    parser.add_argument("--bundle",type=Path,default=repo)
    options=parser.parse_args()
    harness.HERE=options.bundle.resolve()/"TCP平台/MCP"
    asyncio.run(harness.main(options,runner=run))
