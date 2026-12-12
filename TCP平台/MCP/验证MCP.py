"""Exercise the published MCP with the official SDK. All GIL writes go to temporary copies."""
import argparse
import asyncio
import hashlib
import json
import shutil
import socket
import subprocess
import sys
import tempfile
import uuid
import base64
from datetime import datetime
from pathlib import Path
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE))
sys.path.insert(0,str(HERE.parent))
from archive import fields, message, uint, only, values

def isolated_node(encoded):
    # A copied node retains its original outgoing and data-pin references.
    # Build an isolated clone for this single-node graph.
    def pack(field,wire,value):
        if wire==2:return message(field,value)
        return uint(field*8+wire)+(uint(value) if wire==0 else value)
    parts=[]
    for field,wire,value in fields(base64.b64decode(encoded)):
        if field==4:value=b"".join(pack(f,w,v) for f,w,v in fields(value) if f!=5)
        parts.append(pack(field,wire,value))
    return base64.b64encode(b"".join(parts)).decode("ascii")
def req():return uuid.uuid4().hex
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()

async def verify_native_edits(call, client, session, script_id):
    from editor_host import Snapshot, num, pipe_call
    view=Snapshot(pipe_call(session,"snapshot"))
    revision=view.revision
    async def invoke(operation,arguments,write=False):
        nonlocal revision
        params=dict(session=session,operation=operation,arguments=arguments,expectedRevision=revision)
        if write:params["requestId"]=req()
        result=await call(client,"editor_invoke",params)
        revision=result["revision"]
        return result["data"]

    assert (await invoke("script.read",{"id":script_id}))["source"]=="print('离线 MCP 验收')"
    assert (await invoke("catalog.read",{}))["bootstrap"]["size"]>0
    assert "signals" in await invoke("signal.list",{})
    settings=await invoke("log.settings.get",{})
    assert (await invoke("log.settings.set",settings,True))["settingsRevision"]==settings["settingsRevision"]

    # Select a genuine link and attachment from the fixture. This preserves
    # the native node families, pin directions and mount reference kinds.
    def links():
        for (family,gid),(_,row) in view.graphs.items():
            for node in values(only(row,1),3):
                for pin in values(node,4):
                    for link in values(pin,5):
                        owner=only(pin,1)
                        peer=only(link,2)
                        a=dict(nodeId=str(num(node,1)),kind=num(owner,1),index=num(owner,2))
                        b=dict(nodeId=str(num(link,1)),kind=num(peer,1),index=num(peer,2))
                        if (a["kind"],b["kind"])==(3,4):a,b=b,a
                        if (a["kind"],b["kind"]) in ((2,1),(4,3)):
                            yield dict(family=family,id=gid,**{"from":a,"to":b})
    endpoints=next(links())
    def link_count(result):
        return sum(len(p["links"]) for n in result["data"]["items"] for p in n["pins"])
    nodes={"session":session,"graph":{f:endpoints[f] for f in ("family","id")},
           "nodeIds":list({endpoints["from"]["nodeId"],endpoints["to"]["nodeId"]})}
    prior=link_count(await call(client,"editor_graph_get",nodes))
    await invoke("edge.unlink",endpoints,True)
    assert link_count(await call(client,"editor_graph_get",nodes))==prior-1
    await invoke("edge.link",endpoints,True)
    assert link_count(await call(client,"editor_graph_get",nodes))==prior

    def mounts():
        for k,doc in view.documents.items():
            if k[1:3]!=("1","1"):continue
            for payload in values(doc,11):
                for raw in values(payload,1):
                    for comp in values(raw,7):
                        if num(comp,1)!=3:continue
                        for mounted in values(comp,13):
                            groups=[[dict(kind=str(num(r,1)),id=str(num(r,2)),family=str(num(r,501)))
                                     for r in values(slot,1)] for slot in values(mounted,1)]
                            if any(groups):yield k,groups
    mount,groups=next(mounts())
    target=dict(subtype=mount[2],id=mount[3])
    key=dict(zip(("domain","kind","subtype","id"),mount))
    async def mount_refs():
        res=await call(client,"editor_references",dict(session=session,key=key,direction="outgoing",pageSize=100))
        return [r["to"] for r in res["data"]["items"] if r["field"]=="mount.graph"]
    initial=await mount_refs()
    assert initial
    await invoke("mount.set",dict(target,groups=[]),True)
    assert not await mount_refs()
    await invoke("mount.set",dict(target,groups=groups),True)
    assert await mount_refs()==initial
    return {"nativeEdgeUnlinkRelink":True,"nativeMountDetachReattach":True,"catalogSignalsScriptLogSettings":True}

async def run(args,root):
    source=args.level.resolve();orig=sha(source)
    account=root/"123456"/"Beyond_Local_Save_Level";dest=account/source.stem/source.name
    dest.parent.mkdir(parents=True);shutil.copyfile(source,dest)
    if args.gia:
        catalog=root/"Beyond_Local_Export";catalog.mkdir();shutil.copyfile(args.gia,catalog/args.gia.name)
    params=StdioServerParameters(command=sys.executable,args=["-X","utf8",str(HERE/"server.py")],env={"BEYOND_EDITOR_TRACE":"1"} if args.trace else None)
    report={}
    async with Client(params,mode="2026-07-28",read_timeout_seconds=180) as c:
        async def call(client,name,a):
            if args.trace:print(datetime.now().isoformat(timespec="milliseconds"),"call",name,a.get("operation",""),flush=True)
            result=await client.call_tool(name,a)
            if result.is_error:raise AssertionError((name,result.structured_content,result.content))
            payload=result.structured_content
            if args.trace and isinstance(payload.get("data"),dict) and "uiSync" in payload["data"]:
                print("uiSync",payload["data"]["uiSync"],payload["data"].get("syncError",""),flush=True)
            return payload
        listed=await c.list_tools();assert len(listed.tools)==23 and c.protocol_version=="2026-07-28"
        templates=await c.list_resource_templates();assert len(templates.resource_templates)==5
        read=await call(c,"knowledge_search",{"query":"碰撞触发器","pageSize":2});assert read["data"]["total"]>0
        resource=await c.read_resource(read["data"]["items"][0]["resource"]);assert resource.contents[0].text
        opened=await call(c,"editor_open",dict(levelPath=str(dest),openWpf=args.wpf,requestId=req()))
        sid=opened["session"];revision=opened["revision"];assert revision==orig
        try:
            async with Client(params,mode="legacy",read_timeout_seconds=180) as legacy:
                assert len((await legacy.list_tools()).tools)==23 and legacy.protocol_version=="2025-11-25"
                assert (await call(legacy,"editor_attach",{"instance":sid}))["revision"]==revision
                result=await call(c,"editor_resources",{"session":sid,"kind":"5","family":"20000","pageSize":1})
                graphref=result["data"]["items"][0]["key"]
                source_graph=await call(c,"editor_graph_get",{"session":sid,"graph":{"family":"20000","id":graphref["id"]},"pageSize":2})
                sample=source_graph["data"]["items"][0]
                txn={"session":sid,"requestId":req(),"expectedRevision":revision,"changes":[
                  {"operation":"folder.create","arguments":{"category":"4","name":"MCP验收目录","parentId":"1"},"bindResultAs":"dir"},
                  {"operation":"graph.create","arguments":{"family":"20000","name":"MCP验收节点图","folderId":{"$ref":"dir.id"}},"bindResultAs":"graph"},
                  {"operation":"node.add","arguments":{"family":"20000","id":{"$ref":"graph.id"},"nodeId":sample["id"],"recordBase64":isolated_node(sample["recordBase64"])}},
                  {"operation":"node.move","arguments":{"family":"20000","id":{"$ref":"graph.id"},"nodeId":sample["id"],"position":{"x":216.5,"y":80}}},
                  {"operation":"script.create","arguments":{"name":"MCP验收脚本","folderId":"2"},"bindResultAs":"script"},
                  {"operation":"script.write","arguments":{"id":{"$ref":"script.id"},"source":"print('离线 MCP 验收')"}}]}
                preview=await call(c,"editor_transaction",dict(txn,preview=True,requestId=req()));assert sha(dest)==orig
                committed=await call(c,"editor_transaction",txn);revision=committed["revision"]
                assert preview["data"]["candidateRevision"]==revision==sha(dest)
                assert committed["data"]["uiSync"]==("sent" if args.wpf else "no_peer")
                assert await call(legacy,"editor_transaction",txn)==committed
                stale=await legacy.call_tool("editor_transaction",dict(txn,requestId=req()))
                assert stale.is_error and stale.structured_content["error"]["code"]=="REVISION_CONFLICT"
                conflict=await legacy.call_tool("editor_transaction",dict(txn,changes=txn["changes"][:1]))
                assert conflict.is_error and conflict.structured_content["error"]["code"]=="REQUEST_ID_REUSED"
                graph={"family":"20000","id":committed["data"]["results"][1]["id"]}
                after=await call(legacy,"editor_graph_get",{"session":sid,"graph":graph})
                assert after["data"]["items"][0]["position"]=={"x":216.5,"y":80.0}
                key=base64.b64encode(only(base64.b64decode(sample["recordBase64"]),2)).decode()
                # Native Key + a clean second node; exercise the graph-edit entry
                # point, graph resource URI, and remove links when deleting a node.
                second="98765"
                added=await call(c,"editor_graph_edit",dict(session=sid,graph=graph,expectedRevision=revision,requestId=req(),edits=[
                    {"operation":"node.instantiate","arguments":{"nodeId":second,"definitionKeyBase64":key}}]))
                view=await call(c,"editor_graph_get",dict(session=sid,graph=graph))
                assert len(view["data"]["items"])==2
                removed=await call(legacy,"editor_graph_edit",dict(session=sid,graph=graph,expectedRevision=added["revision"],requestId=req(),edits=[
                    {"operation":"node.remove","arguments":{"nodeId":second}}]))
                revision=removed["revision"]
                folder=await call(legacy,"editor_invoke",{"session":sid,"operation":"folder.list","arguments":{}})
                assert any(f["name"]=="MCP验收目录" for f in folder["data"]["folders"])
                # Changing a later step must roll back earlier edits in the same transaction.
                failed=await c.call_tool("editor_transaction",dict(txn,expectedRevision=revision,requestId=req(),changes=[
                    {"operation":"graph.rename","arguments":dict(graph,name="不应写入")},
                    {"operation":"node.move","arguments":dict(graph,nodeId="99999999",position={"x":1,"y":1})}]))
                assert failed.is_error and sha(dest)==revision
                script=committed["data"]["results"][4]["id"]
                exported=await call(c,"editor_script_export",{"session":sid,"requestId":req(),"revision":revision,
                    "script":{"domain":"0","kind":"30","subtype":"0","id":script},"destination":str(root/"script.gia")})
                blob=exported["data"]["blob"]
                chunk=await call(c,"editor_blob_read",{"resource":blob["uri"],"offset":0,"length":blob["size"]})
                upload=await call(c,"editor_blob_write",{"phase":"begin","requestId":req()})
                up=upload["data"]["uploadId"]
                await call(c,"editor_blob_write",{"phase":"append","requestId":req(),"uploadId":up,"base64":chunk["data"]["base64"],"offset":0})
                await call(c,"editor_blob_write",{"phase":"finish","requestId":req(),"uploadId":up,"sha256":blob["sha256"],"size":blob["size"]})
                catalog=await call(c,"editor_invoke",{"session":sid,"operation":"asset.catalog","arguments":{}})
                imp=await call(c,"editor_asset_import",{"session":sid,"requestId":req(),"expectedRevision":revision,"package":blob["uri"],"catalogRevision":catalog["data"]["catalogRevision"]})
                revision=imp["revision"]
                if args.gia:
                    item=next(f for f in catalog["data"]["files"] if f["name"]==args.gia.name)
                    imp=await call(c,"editor_asset_import",{"session":sid,"requestId":req(),"expectedRevision":revision,"package":item["uri"],"catalogRevision":catalog["data"]["catalogRevision"]})
                    assert imp["data"]["documents"]==12970 and sha(dest)==imp["revision"]
                    report["importedDocuments"]=imp["data"]["documents"]
                    assert imp["data"]["mappedKeys"]==12970 and imp["data"]["mappingBlob"]["size"]>0
                    report["assetKeyMappings"]=imp["data"]["mappedKeys"]
                    assert imp["data"]["uiSync"]==("sent" if args.wpf else "no_peer")
                    report["fullImportUiSync"]=imp["data"]["uiSync"]
                    if args.wpf:
                        await asyncio.sleep(5)
                        live=await call(c,"editor_attach",{"instance":sid})
                        assert live["revision"]==sha(dest) and live["data"]["connections"]>0
                        report["wpfConnectedAfterImport"]=True
                report.update(tools=23,templates=5,transports=["stdio"],protocols=["2025-11-25","2026-07-28"],transaction=True,preview=True,
                              idempotentAcrossClients=True,revisionConflict=True,rollback=True,graphPosition=after["data"]["items"][0]["position"],
                              scriptExportAndBlobImport=True,knowledgeHits=read["data"]["total"],uiSync=committed["data"]["uiSync"])
            if args.http:
                with socket.socket() as sock:
                    sock.bind(("127.0.0.1",0));port=sock.getsockname()[1]
                p=subprocess.Popen([sys.executable,"-X","utf8",HERE/"server.py","--transport","http","--port",str(port)],
                                   stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
                try:
                    for _ in range(100):
                        try:
                            with socket.create_connection(("127.0.0.1",port),timeout=.2):break
                        except OSError:await asyncio.sleep(.1)
                    for mode in ("legacy","2026-07-28"):
                        async with Client(f"http://127.0.0.1:{port}/mcp",mode=mode) as http:
                            assert len((await http.list_tools()).tools)==23
                            attach=await call(http,"editor_attach",{"instance":sid});assert attach["revision"]==sha(dest)
                    report["transports"].append("streamable-http")
                finally:p.terminate();p.wait()
            if args.hold:
                print(json.dumps({"session":sid,"copy":str(dest),"ready":True}),flush=True)
                await asyncio.sleep(args.hold)
        finally:
            closed=await c.call_tool("editor_close",{"session":sid,"requestId":req()})
            if sys.exc_info()[0] is None:assert not closed.is_error,closed.structured_content
        for _ in range(50):
            all_sessions=await call(c,"editor_sessions",{})
            if sid not in [s["instance"] for s in all_sessions["data"]["sessions"]]:break
            await asyncio.sleep(.2)
        else:raise AssertionError("Test host still running")
        reopened=await call(c,"editor_open",dict(levelPath=str(dest),openWpf=False,requestId=req()))
        try:
            again=await call(c,"editor_graph_get",{"session":reopened["session"],"graph":graph})
            assert again["data"]["items"][0]["position"]=={"x":216.5,"y":80.0}
            report["reopened"]=True
            if args.details:
                report.update(await verify_native_edits(call,c,reopened["session"],script))
        finally:await call(c,"editor_close",dict(session=reopened["session"],requestId=req()))
    assert sha(source)==orig
    return dict(report,originalSHA256=orig,copySHA256=sha(dest),originalUnchanged=True)

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--level",required=True,type=Path);p.add_argument("--gia",type=Path)
    p.add_argument("--wpf",action="store_true");p.add_argument("--http",action="store_true")
    p.add_argument("--trace",action="store_true")
    p.add_argument("--details",action="store_true",help="验证已有连线和带图挂载对象的拆卸与恢复，需含这两类资源的样本")
    p.add_argument("--hold",type=int,default=0);p.add_argument("--report",type=Path)
    args=p.parse_args()
    with tempfile.TemporaryDirectory(prefix="editor-mcp-check-") as tmp:
        result=asyncio.run(run(args,Path(tmp)))
    text=json.dumps(result,ensure_ascii=False,indent=2);print(text)
    if args.report:args.report.write_text(text+"\n",encoding="utf8")
