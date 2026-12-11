"""Use the official MCP client, real log records and a disposable level copy."""
import argparse
import asyncio
import base64
import hashlib
import json
import os
import shutil
import sys
import tempfile
import uuid
from pathlib import Path
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from archive import only, values, message


async def check(args, root):
    before = hashlib.sha256(args.level.read_bytes()).hexdigest()
    account = root / os.environ.get("BEYOND_UID","123456789")
    level = account / "Beyond_Local_Save_Level" / args.level.stem / args.level.name
    level.parent.mkdir(parents=True)
    shutil.copyfile(args.level, level)
    logs = account / "Beyond_Debug_Log"
    shutil.copytree(args.logs, logs)
    graph = {"family": args.family, "id": args.graph}
    result = {}
    async with Client(StdioServerParameters(command=sys.executable,args=["-X","utf8",str(HERE/"server.py")]),
                      mode="legacy",read_timeout_seconds=120) as client:
        async def call(name, data):
            reply = await client.call_tool(name, data)
            assert not reply.is_error, (name,reply.structured_content)
            return reply.structured_content
        opened = await call("editor_open",dict(levelPath=str(level),openWpf=args.wpf,requestId=uuid.uuid4().hex))
        sid = opened["session"]
        async def invoke(op, params=None, write=False):
            data = dict(session=sid,operation=op,arguments=params or {})
            if write: data.update(expectedRevision=before,requestId=uuid.uuid4().hex)
            return (await call("editor_invoke",data))["data"]
        try:
            rows = (await call("editor_logs",dict(session=sid,graph=graph)))["data"]["items"]
            count = 0
            trace_steps = 0
            for row in rows:
                blob = row["blob"]
                part = await call("editor_blob_read",dict(resource=blob["uri"],offset=0,length=blob["size"]))
                records = values(base64.b64decode(part["data"]["base64"]),1)
                source = (logs / row["file"]).read_bytes()
                source_rows = values(source[8:8+int.from_bytes(source[4:8],"big")],1)
                assert all(r in source_rows and only(only(r,7),2)==int(args.graph) for r in records)
                count += len(records)
                trace = await invoke("debug.trace.read",dict(resource=blob["uri"],offset=0,limit=1))
                expected = [step for r in records for block in values(r,21) for step in values(block,1)]
                assert trace["total"]==len(expected)
                if expected:
                    assert trace["items"][0]["recordBase64"]==base64.b64encode(expected[0]).decode()
                    assert trace["items"][0]["nodePath"]
                trace_steps += len(expected)
            assert count > 0
            result.update(matchedRows=count,matchedFiles=len(rows),traceSteps=trace_steps)
            async def poll(cursor):
                return await invoke("debug.logs.follow",dict(cursor=cursor,waitMs=0))
            baseline=await poll("")
            assert baseline["baseline"] and not baseline["events"]
            new_log=logs/"MCP增量验收.gia"
            frame=message(1,records[0])
            def file_body(body):
                return source[:4]+len(body).to_bytes(4,"big")+body
            new_log.write_bytes(file_body(frame)[:-1])
            assert not (await poll(baseline["cursor"]))["events"]
            new_log.write_bytes(file_body(frame))
            created=await poll(baseline["cursor"])
            assert [(e["change"],e["rows"]) for e in created["events"]]==[("created",1)]
            new_log.write_bytes(file_body(frame+frame))
            appended=await poll(created["cursor"])
            assert [(e["change"],e["firstRow"],e["rows"]) for e in appended["events"]]==[("appended",1,1)]
            assert not (await poll(appended["cursor"]))["events"]
            result["followCreatedAppendedAndDeduplicated"]=True
            settings = await invoke("debug.watch.get")
            clients=await call("editor_resources",dict(session=sid,family="20002",pageSize=1))
            client_graph={"family":"20002","id":clients["data"]["items"][0]["key"]["id"]}
            put = await invoke("debug.watch.set",dict(settingsRevision=settings["settingsRevision"],graphs=[graph,client_graph],includeClientScripts=True),True)
            read = await invoke("debug.watch.get")
            assert read["server"]==[{"type":"1","id":args.graph}] and read["client"]==[{"type":"1","id":client_graph["id"]}]
            assert read["enabled"] and read["includeClientScripts"]
            assert read["settingsRevision"]==put["settingsRevision"]
            result["watch"]=read
            stale=await client.call_tool("editor_invoke",dict(session=sid,operation="debug.watch.set",
                requestId=uuid.uuid4().hex,expectedRevision=before,arguments=dict(settingsRevision=settings["settingsRevision"],graphs=[])))
            assert stale.is_error and stale.structured_content["error"]["code"]=="REVISION_CONFLICT"
            if args.watch_frame:
                frame=args.watch_frame.read_bytes()
                assert int.from_bytes(frame[6:8],"big")==3001 and int.from_bytes(frame[8:12],"big")==len(frame)-14
                captured=frame[12:-2].translate(bytes(i^234 for i in range(256)))
                native=only(captured,1)
                section=only(level.read_bytes()[20:-4],10)
                keys={only(k,5):only(k,2) for g in values(section,1) for k in [only(only(g,1),1)]}
                graphs=[{"family":str(keys[i]),"id":str(i)} for tag in (3,4) for key in values(native,tag) for i in values(key,2)]
                await invoke("debug.watch.set",dict(settingsRevision=read["settingsRevision"],graphs=graphs,
                    enabled=bool(values(native,2)),includeClientScripts=bool(values(native,5))),True)
                saved=await invoke("log.settings.get")
                assert base64.b64decode(saved["requestBase64"])==captured
                result["real3001ByteExact"]={"file":args.watch_frame.name,"server":len(values(native,3)),
                                            "client":len(values(native,4)),"bytes":len(captured)}
            result["watchUiSync"]=put["uiSync"]
            if args.wpf:
                cap=await call("editor_describe",dict(session=sid,operation="ui.select"))
                assert cap["data"]["available"]
                state = await invoke("ui.window")
                print(json.dumps(dict(session=sid,window=state),ensure_ascii=False),flush=True)
                result["window"]=state
                if args.wait_background:
                    for _ in range(120):
                        if not (await invoke("ui.window"))["foreground"]:break
                        await asyncio.sleep(.25)
                    else:raise AssertionError("本次验证需要先切换到另一窗口")
                    result["foregroundBeforeRequest"]=False
                focused = await invoke("ui.focus",write=True)
                assert focused["foreground"]
                result["foregroundVerified"]=True
                selection = await invoke("ui.selection")
                print(json.dumps(selection,ensure_ascii=False)[:5000],flush=True)
                if args.hold: await asyncio.sleep(args.hold)
                selection = await invoke("ui.selection")
                items = [i for i in selection["items"] if i["enabled"] and i["visible"]]
                branch=next((i for i in items if i["expansion"]=="Collapsed" and i["captions"]),None)
                if branch:
                    opened_branch=await invoke("ui.expand",dict(element=branch["id"]),True)
                    expanded=await invoke("ui.selection")
                    assert opened_branch["expansion"]=="Expanded" and len(expanded["items"])>len(selection["items"])
                    creation=next((i for i in expanded["items"] if i["control"]=="ControlType.TreeItem" and "创建事件" in i["captions"]),None)
                    if creation:
                        await invoke("ui.select",dict(element=creation["id"]),True)
                        children=await invoke("ui.selection")
                        player=next((i for i in children["items"] if i["control"]=="ControlType.DataItem" and "玩家创建时" in i["captions"]),None)
                        if player:
                            picked=await invoke("ui.select",dict(element=player["id"]),True)
                            assert picked["selected"]
                            result["selectedGraphInExplorer"]=picked["captions"]
                    closed_branch=await invoke("ui.collapse",dict(element=branch["id"]),True)
                    assert closed_branch["expansion"]=="Collapsed"
                    result["expandedAndCollapsed"]=branch["captions"]
                    items=[i for i in (await invoke("ui.selection"))["items"] if i["enabled"] and i["visible"]]
                target = next((i for i in items if not i["selected"]),next(iter(items),None))
                if target:
                    changed = await invoke("ui.select",dict(element=target["id"]),True)
                    observed = await invoke("ui.selection")
                    assert changed["selected"] and any(i["id"]==target["id"] and i["selected"] for i in observed["items"])
                    result["selectedControl"]=changed
                result["visibleSelectionProviders"]=len(items)
            else:
                cap=await call("editor_describe",dict(session=sid,operation="ui.select"))
                assert not cap["data"]["available"]
                error = await client.call_tool("editor_invoke",dict(session=sid,operation="ui.window",arguments={}))
                assert error.is_error and error.structured_content["error"]["code"]=="NO_WPF"
            assert hashlib.sha256(level.read_bytes()).hexdigest()==before
        finally:
            await call("editor_close",dict(session=sid,requestId=uuid.uuid4().hex))
    assert hashlib.sha256(args.level.read_bytes()).hexdigest()==before
    return dict(result,originalAndCopySHA256=before)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--level",type=Path,required=True)
    parser.add_argument("--logs",type=Path,required=True)
    parser.add_argument("--family",default="20000")
    parser.add_argument("--graph",default="1073741832")
    parser.add_argument("--wpf",action="store_true")
    parser.add_argument("--hold",type=int,default=0)
    parser.add_argument("--wait-background",action="store_true",help="等待窗口转入后台，再测试聚焦")
    parser.add_argument("--report",type=Path)
    parser.add_argument("--watch-frame",type=Path)
    args=parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="offline-wpf-debug-") as tmp:
        report=asyncio.run(check(args,Path(tmp)))
    output=json.dumps(report,ensure_ascii=False,indent=2)
    print(output)
    if args.report: args.report.write_text(output+"\n","utf8")
