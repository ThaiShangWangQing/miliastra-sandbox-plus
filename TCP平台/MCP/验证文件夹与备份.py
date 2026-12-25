"""Exercise the public adapter on a temporary project with native automatic and complete backups."""
import argparse
import asyncio
import json
from pathlib import Path
import shutil
import sys
import tempfile
import uuid
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from 验证信号编辑 import digest, host, step
from editor_host import Snapshot, pipe_call, encode, only, values
from archive import number


async def check(client, exe, source, directory):
    path = directory/source.name
    original = digest(source)
    shutil.copyfile(source,path)
    note = path.with_suffix(".gil.comments.json")
    note.write_text('{"before":[]}',"utf8")
    lua = directory/"external_lua_file/sub/test.lua"
    lua.parent.mkdir(parents=True)
    lua.write_bytes(b"return 7")
    with host(exe,path) as session:
        async def invoke(op, fail=False, **args):
            params = dict(session=session,operation=op,arguments=args,expectedRevision=digest(path),requestId=uuid.uuid4().hex)
            result = await client.call_tool("editor_invoke",params)
            response = result.structured_content
            assert result.is_error == fail and response, (op, response)
            assert digest(path)==response.get("revision",params["expectedRevision"])
            return response["error" if fail else "data"]

        catalog = (await client.call_tool("editor_operations",{"session":session})).structured_content["data"]
        ops = {row["operation"]:row for row in catalog["items"]}
        assert len(ops)==catalog["total"] and ops["backup.restore"]["available"]
        assert not ops["ui.open"]["available"]
        assert (await invoke("ui.open",fail=True,resource="signals"))["code"]=="NO_WPF"
        assert (await invoke("validation.run",limit=2))["total"]>=2
        snapshot = await invoke("backup.create",label="测试起点")
        base = snapshot["id"]
        assert (await invoke("backup.get",id=base))["files"]==3
        await invoke("backup.restore",fail=True,id="../invalid")
        await invoke("folder.create",fail=True,category="4",parentId="1",name=" ")
        tx = {"session":session,"expectedRevision":original,"requestId":uuid.uuid4().hex,"changes":[
            dict(step("folder.create",category="4",parentId="1",name="测试一级"),bindResultAs="top"),
            dict(step("folder.create",category="4",parentId={"$ref":"top.id"},name="测试二级"),bindResultAs="child"),
            dict(step("graph.create",family="20000",folderId={"$ref":"child.id"},name="新图"),bindResultAs="graph"),
            step("graph.duplicate",family="20000",id={"$ref":"graph.id"},folderId={"$ref":"child.id"},name="复制图")]}
        result = (await client.call_tool("editor_transaction",tx)).structured_content
        assert result["status"]=="ok",result
        assert (await client.call_tool("editor_transaction",tx)).structured_content==result
        assert result["data"]["backup"]["revision"]==original
        root, nested, graph, clone = [item["id"] for item in result["data"]["results"]]
        assert graph!=clone
        described = await client.call_tool("editor_describe", {"session":session,"operation":"graph.duplicate"})
        assert described.structured_content["data"]["transactional"]
        before = digest(path)
        preview = await client.call_tool("editor_graph_edit", dict(session=session,expectedRevision=before,
            requestId=uuid.uuid4().hex,graph=dict(family="20000",id=clone),preview=True,
            edits=[step("graph.duplicate",name="仅预演",folderId=root)]))
        assert not preview.is_error and not preview.structured_content["data"]["committed"]
        assert before == digest(path)
        assert len((await invoke("folder.path",category="4",id=nested))["path"])==3
        assert (await invoke("folder.tree",category="4",id=root))["roots"][0]["children"][0]["id"]==nested
        search=await invoke("folder.search",category="4",id=root,query="复制图",pageSize=1)
        assert search["total"]==1 and search["items"][0]["id"]==clone,search
        await invoke("folder.move",category="4",id=root,parentId=nested,fail=True)
        await invoke("folder.move",category="4",id=nested,parentId="1")
        assert (await invoke("folder.get",category="4",id=nested))["name"]=="测试二级"
        copied=(await invoke("folder.duplicate",category="4",id=nested,parentId=root,name="连图复制"))["results"][0]
        assert len(copied["resources"])==2
        assert (await invoke("folder.contents",category="4",id=root,recursive=True))["total"]==3
        await invoke("graph.move",family="20000",id=clone,folderId=root)
        await invoke("folder.delete",category="4",id=nested)
        target = dict(family="20000",id=clone,nodeId="1")
        key=number(1,10001)+number(2,20000)+number(3,22000)+number(5,92)
        await invoke("node.instantiate",**target,definitionKeyBase64=encode(key))
        await invoke("pin.add",**target,kind=2,index=0)
        await invoke("pin.add",**target,kind=2,index=99,fail=True)
        pins=await invoke("pin.list",**target)
        assert pins["total"]>=1 and any(p["kind"]==2 and p["index"]==0 for p in pins["items"])
        for fmt in ["json","gia"]:
            file=directory/("副本."+fmt)
            exported=await invoke("graph.export",family="20000",id=clone,destination=str(file))
            assert digest(file)==exported["sha256"]
            await invoke("graph.export",family="20000",id=clone,destination=str(file),fail=True)
        view=Snapshot(pipe_call(session,"snapshot"))
        for (family, gid),(_,raw) in view.graphs.items():
            variables=values(only(raw,1),6)
            if not variables: continue
            await invoke("variable.add",family=family,id=gid,recordBase64=encode(variables[0]))
            changed=only(Snapshot(pipe_call(session,"snapshot")).graph(family,gid)[1],1)
            assert values(changed,6)==variables+[variables[0]] and values(changed,7)==values(only(raw,1),7)
            await invoke("variable.remove",family=family,id=gid,index=len(variables))
            break
        note.write_text('{"after":[]}',"utf8")
        lua.write_bytes(b"return 9")
        first=await invoke("backup.list",pageSize=1)
        assert first["total"]>1 and (await invoke("backup.list",pageSize=1,cursor=first["nextCursor"]))["items"]
        preview=await invoke("backup.restore",id=base,preview=True)
        assert not preview["committed"] and preview["candidateRevision"]==original and digest(path)!=original
        restored=await invoke("backup.restore",id=base)
        assert restored["committed"] and digest(path)==original and lua.read_bytes()==b"return 7"
        assert json.loads(note.read_text("utf8"))=={"before":[]}
        safety = restored["beforeRestore"]["id"]
        await invoke("backup.restore",id=safety)
        assert lua.read_bytes()==b"return 9" and digest(path)!=original
        legacy=next(x for x in (await invoke("backup.list"))["items"] if x["type"]=="gil")
        await invoke("backup.restore",id=legacy["id"])
        assert digest(path)==original and lua.read_bytes()==b"return 9"
        manual = directory/"TCP平台备份"/"AI-测试副本.gil"
        shutil.copyfile(path,manual)
        assert (await invoke("backup.get",id="manual-"+original))["label"]==manual.name
        await invoke("backup.restore",id="manual-"+original,preview=True)
        files=directory/"TCP平台备份"/(source.name+".mcp-"+base)/"files"
        (files/source.name).write_bytes(b"invalid")
        await invoke("backup.restore",id=base,fail=True)
        assert digest(path)==original and lua.read_bytes()==b"return 9"
        protect = (await invoke("backup.create",label="中断恢复测试"))["id"]
    # Simulate a stop after installing a replacement .gil and sidecars, before
    # the host could finalize the journal. Reopening must restore the originals.
    pending = directory/"TCP平台备份"/(source.name+".mcp-pending")
    pending.mkdir()
    (pending/"restore.json").write_text(json.dumps(dict(level=path.name,safetyId=protect,full=True)),"utf8")
    path.replace(pending/"original-0")
    note.replace(pending/"original-1")
    (pending/"absent-2").touch()
    lua.parents[1].replace(pending/"original-3")
    path.write_bytes(b"incomplete")
    note.write_bytes(b"{}")
    setting=directory/(path.name+".logsettings.pb")
    setting.write_bytes(b"incomplete")
    with host(exe,path):
        assert not pending.exists() and digest(path)==original and not setting.exists()
        assert lua.read_bytes()==b"return 9" and json.loads(note.read_text("utf8"))=={"after":[]}
    assert digest(source)==original
    print("目录、复制、导出、完整快照、预演、自动备份及篡改拒绝通过",len(ops))


async def main(args):
    with tempfile.TemporaryDirectory() as tmp:
        params = StdioServerParameters(command=sys.executable,args=["-I","-X","utf8","-B",str(HERE/"server.py")],
                                       env={"LOCALAPPDATA":tmp,"TEMP":tmp,"TMP":tmp})
        async with Client(params,mode="2026-07-28",read_timeout_seconds=180) as client:
            await check(client,args.exe.resolve(),args.level.resolve(),Path(tmp))


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level",type=Path)
    parser.add_argument("--exe",type=Path,default=HERE.parent/"原生路径还原-CSharp/bin/r3.25/NativeSession.exe")
    asyncio.run(main(parser.parse_args()))
