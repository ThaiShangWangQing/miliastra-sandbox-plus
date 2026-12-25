"""Use the public protocol and a real offline WPF on a throwaway project copy.
The unsaved change uses the native comment model. No mouse automation is needed.
"""
import argparse
import asyncio
import base64
import json
from pathlib import Path
import shutil
import sys
import uuid

repo=Path(__file__).resolve().parents[1]
sys.path[:0]=[str(repo/"TCP平台/MCP"),str(repo/"TCP平台")]
import 验证WPF画布 as harness
from archive import only, values


def uid():
    return uuid.uuid4().hex


async def exercise(client,args,tmp):
    source=args.level.resolve(strict=True)
    original=harness.digest(source)
    dest=tmp/"123456"/"Beyond_Local_Save_Level"/source.stem/source.name
    dest.parent.mkdir(parents=True)
    shutil.copyfile(source,dest)
    async def call(name,**kw):
        result=await client.call_tool(name,kw)
        if result.is_error:
            raise AssertionError(str(result.structured_content)[:500])
        return result.structured_content
    async def op(name,fail=False,**kw):
        revision=(await call("editor_attach",instance=sid))["revision"]
        out=await client.call_tool("editor_invoke",dict(operation=name,arguments=kw,session=sid,
            requestId=uid(),expectedRevision=revision))
        result=out.structured_content
        if out.is_error != fail:
            raise AssertionError((name,str(result)[:600]))
        if fail:
            assert result["error"]["code"]=="EDIT_CONFLICT",result
            return result["error"]
        data=result["data"]
        if name in ("node.instantiate","node.remove","node.move","pin.set","graph.rename"):
            print(name,data.get("uiSync"),data.get("canvasUpdates"),data.get("syncError"),flush=True)
            assert data["uiSync"]=="applied",data
        return data
    async def close():
        await call("editor_close",session=sid,requestId=uid())
        for _ in range(100):
            await asyncio.sleep(.35)
            if not any(x["instance"]==sid for x in (await call("editor_sessions"))["data"]["sessions"]):
                return
        raise RuntimeError("Test worker did not exit")
    def definition(number):
        d=defs[str(number)]
        return base64.b64encode(bytes.fromhex(d["nativeKeys"][d["families"].index(20000)])).decode()
    defs=json.loads((args.bundle/"数据/编辑器补充/node_defs.json").read_bytes())
    g=dict(family="20000",id=args.graph)
    human="人工草稿-"+uid()[:8]
    sid=(await call("editor_open",levelPath=str(dest),openWpf=True,requestId=uid()))["session"]
    try:
        await asyncio.sleep(1.2)
        opened=await op("ui.open",**g)
        node=dict(g,nodeId=args.node)
        before=await op("graph.introspect",nodeIds=[args.node])
        point=before["nodes"][0]["position"]
        target={"x":float(int(point["x"])+123),"y":float(int(point["y"])+23)}
        note=await op("graph.comment.create",**g,x=-500,y=-300,text=human)
        assert human.encode() not in dest.read_bytes()
        live=(await call("editor_graph_get",session=sid,graph=g))["data"]
        saved=(await call("editor_graph_get",session=sid,graph=g,view="saved"))["data"]
        assert live["source"]=="live" and saved["source"]=="saved"
        assert live["graphSha256"]!=saved["graphSha256"]
        moved=await op("node.move",**node,position=target)
        assert moved["mergedCanvasGraphs"]==[g["family"]+"/"+g["id"]]
        assert (await op("graph.introspect",nodeIds=[args.node]))["nodes"][0]["position"]==target
        assert human.encode() in base64.b64decode((await op("graph.capture"))["nativeGraphBase64"])
        assert human.encode() in dest.read_bytes()
        assert (await op("graph.save",**g))["saved"]
        # Read the same comment twice: an intervening edit must invalidate
        # the destructive operation but leave the live canvas usable.
        comment=next(x for x in (await op("graph.comment.list",**g))["comments"] if x["text"]==human)
        await op("graph.comment.update",**g,commentId=comment["commentId"],text=human+"!",expectedCommentVersion=comment["version"])
        await op("graph.comment.delete",fail=True,**g,commentId=comment["commentId"],expectedCommentVersion=comment["version"])
        assert any(x["text"]==human+"!" for x in (await op("graph.comment.list",**g))["comments"])
        if args.other:
            other=dict(g,id=args.other)
            await op("ui.open",**other)
            await op("node.move",**node,position={"x":target["x"]+10,"y":target["y"]})
            assert (await op("graph.current"))["id"]==args.other
            await op("ui.open",**g)
            assert (await op("graph.introspect",nodeIds=[args.node]))["nodes"][0]["position"]["x"]==target["x"]+10
            await op("node.move",**node,position=target)
            print("background tab updated",flush=True)
        item=dict(g,nodeId="13251")
        await op("node.instantiate",**item,definitionKeyBase64=definition(1))
        assert (await op("graph.current"))["nodeCount"]==opened["nodeCount"]+1
        await op("pin.set",**item,index=0,value="常量回读",valueType="string")
        pins=(await op("pin.list",**item,view="live"))["items"]
        assert any(p.get("value")=="常量回读" for p in pins),pins
        await op("node.move",**item,position=dict(x=444,y=123))
        assert (await op("graph.introspect",nodeIds=["13251"]))["nodes"][0]["position"]==dict(x=444,y=123)
        await op("node.remove",**item)
        assert (await op("graph.current"))["nodeCount"]==opened["nodeCount"]
        # A delete against an open graph cannot be allowed to discard the user's work.
        rev=harness.digest(dest)
        await op("graph.delete",fail=True,**g)
        assert harness.digest(dest)==rev
        assert (await call("editor_attach",instance=sid))["data"]["lastConflict"]
        assert (await op("graph.current"))["id"]==g["id"]
        print("delete protected",flush=True)
    finally:
        await close()
        assert harness.digest(source)==original
    sid=(await call("editor_open",levelPath=str(dest),openWpf=False,requestId=uid()))["session"]
    try:
        read=(await call("editor_graph_get",session=sid,graph=g,nodeIds=[args.node]))["data"]
        assert read["items"][0]["position"]==target and human.encode() in dest.read_bytes()
        print("PASS: merged live draft, verified edits, conflict and reopen",flush=True)
    finally:
        await close()
        assert harness.digest(source)==original


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("level",type=Path)
    parser.add_argument("--graph",required=True)
    parser.add_argument("--node",required=True)
    parser.add_argument("--other")
    parser.add_argument("--bundle",type=Path,default=repo)
    options=parser.parse_args()
    harness.HERE=options.bundle.resolve()/"TCP平台/MCP"
    asyncio.run(harness.main(options,runner=exercise))
