"""Integration test. Always use the production online adapter against a private level and WPF copy."""
import argparse
import asyncio
import base64
import json
from pathlib import Path
import shutil
import sys
import tempfile
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parent))
from verify_online_read import fixture, fingerprint, sample_info

async def exercise(args, client, tmp, gil, pid):
    for _ in range(150):
        r=await client.call_tool("online_sessions",{})
        candidates=[s for s in r.structured_content["data"]["sessions"] if s.get("pid")==pid and s.get("session")]
        if candidates:break
        await asyncio.sleep(.25)
    s,=candidates
    assert s["levelId"]==gil.stem and s['uid']=='123456'
    target=dict(pid=pid,session=s["session"])
    for _ in range(160):
        if b" recv 1019 " in (tmp/"host.err").read_bytes():break
        await asyncio.sleep(.25)
    else:raise AssertionError("missing 1019")
    await asyncio.sleep(.65)
    async def run(op, tool, params, fail=False):
        req=dict(**target,operation=op,arguments=params) if tool!="online_graph_edit" else dict(**target,**params)
        r=await client.call_tool(tool,req)
        v=r.structured_content or {}
        if bool(r.is_error)!=fail:raise AssertionError((op,str(v)[:385]))
        if fail:
            print('rejected',op,v.get('code'),flush=True)
            return v
        assert v['status']=='ok'
        data=v['data']
        print('ok',op,str({k:data.get(k) for k in ('id','folderId','observed','verifiedInWpf','changed','historyAfter','saveRequested','detail') if k in data})[:185],flush=True)
        return data
    async def invoke(op,**kw):return await run(op,"online_invoke",kw)
    async def read(op,**kw):return await run(op,"online_query",kw)
    g=dict(family="20000",id=args.graph)
    if getattr(args,"reload_marker",None):
        await invoke("ui.open",**g)
        info=await read("pin.list",**g,nodeId="13242",view="live")
        assert any(p.get("value")==args.reload_marker for p in info["items"])
        print("PASS reopened via fresh WPF and host",flush=True)
        return
    defs=json.loads((args.bundle/"数据/编辑器补充/node_defs.json").read_bytes())
    def definition(number,family=20000):
        d=defs[str(number)]
        return base64.b64encode(bytes.fromhex(d['nativeKeys'][d['families'].index(family)])).decode()
    failed=[]
    async def test(name,fn):
        if args.only and name not in args.only.split(','):return
        try:await fn()
        except Exception as exc:
            failed.append(name)
            print('FAILED',name,str(exc)[:420],flush=True)
    unique=uuid.uuid4().hex[:7]
    async def folders():
        c=dict(category='4')
        f=await invoke('folder.create',**c,parentId='1',name='测试甲'+unique)
        assert f['observed'] and f['id']
        fid=f['id']
        f=await invoke('folder.rename',**c,id=fid,name='测试乙'+unique)
        assert f['observed']
        a=await invoke('graph.create',family='20000',name='测试图'+unique,folderId=fid)
        assert a['observed'] and a['id']
        ref=dict(family='20000',id=a['id'])
        assert (await invoke('graph.rename',**ref,name='测试新图'+unique))['observed']
        b=await invoke('graph.duplicate',**ref,folderId=fid,name='测试副图'+unique)
        assert b['observed'] and b['id']!=a['id']
        child=await invoke('folder.create',**c,parentId=fid,name='测试子'+unique)
        dup=await invoke('folder.duplicate',**c,id=fid,parentId='1',name='测试复制'+unique)
        assert dup['complete'] and len(dup['items'])==4,dup
        assert (await invoke('folder.move',**c,id=child['id'],parentId='1'))['observed']
        assert (await invoke('resource.move',**c,page='800',id=b['id'],folderId='2'))['observed']
        assert (await invoke('graph.move',**ref,folderId='2'))['observed']
        await run('graph.delete','online_invoke',dict(**ref,expectedName='错误名称'),True)
        assert (await invoke('graph.delete',**ref,expectedName='测试新图'+unique))['observed']
        assert (await invoke('graph.delete',family='20000',id=b['id'],expectedName='测试副图'+unique))['observed']
        assert (await invoke('folder.delete',**c,id=fid,expectedName='测试乙'+unique))['observed']
    async def saved_definition(label, matches):
        from archive import only
        # WPF model updates precede 1014. Retry the independent file read,
        # never the mutation. A busy host may hold a short exclusive handle.
        for _ in range(60):
            try:
                raw=gil.read_bytes()
                if matches(only(raw[20:-4],10)):
                    print('verified saved',label,flush=True)
                    return
            except (PermissionError,FileNotFoundError):
                pass
            await asyncio.sleep(.15)
        raise AssertionError(label+' was not confirmed in the isolated GIL')

    async def signals():
        from archive import only,values
        name='联调'+unique
        new=name+'甲'
        def check(section,expected,param=None,kind=None):
            rows=[row for table in values(section,5) for row in values(table,3)
                  if next(iter(values(row,3)),None) in (name.encode(),new.encode())]
            if expected is None:return not rows
            if len(rows)!=1 or only(rows[0],3)!=expected.encode():return False
            parameters=[(only(p,1).decode(),only(p,2)) for p in values(rows[0],4)]
            keys={k for slot in (1,2,7,9) for k in values(rows[0],slot)}
            registered={k for table in values(section,5) for k in values(table,2)}
            defined={k for doc in values(section,2) for body in values(doc,1)
                     for hdr in values(body,4) for k in values(hdr,1)}
            return parameters==[(param,kind)] and len(keys)>=3 and keys<=registered and keys<=defined
        r=await invoke('signal.create',name=name,parameters=[dict(type='int',name='值')])
        assert r['verifiedInWpf']
        await saved_definition('signal.create',lambda section:check(section,name,'值',3))
        assert (await invoke('signal.rename',name=name,newName=new))['verifiedInWpf']
        await saved_definition('signal.rename',lambda section:check(section,new,'值',3))
        assert (await invoke('signal.edit',name=new,parameters=[dict(type='string',name='文本')]))['verifiedInWpf']
        await saved_definition('signal.edit',lambda section:check(section,new,'文本',6))
        assert (await invoke('signal.delete',name=new))['verifiedInWpf']
        await saved_definition('signal.delete',lambda section:check(section,None))

    async def saved_compound(label,reply):
        from archive import only,values
        from hashlib import sha256
        def check(section):
            definitions=[body for doc in values(section,2) for body in values(doc,1)
                         if sha256(body).hexdigest()==reply['definitionSha256'].lower()]
            if len(definitions)!=1:return False
            body=definitions[0]
            hdr=only(body,4)
            implementation=only(hdr,4)
            if str(only(only(hdr,1),5))!=reply['id'] or str(only(implementation,5))!=reply['implementationId']:
                return False
            return (only(body,200).decode()==reply['name'] and only(body,201).decode()==reply['description']
                    and any(only(only(row,1),1)==implementation for row in values(section,4)))
        await saved_definition(label,check)

    async def compounds():
        stem='定义'+unique
        created=await invoke('compound.create',name=stem,description='说明A')
        assert created['verifiedInWpf'] and int(created['implementationId'])>0
        await saved_compound("compound.create",created)
        cid=created['id']
        out=await invoke('compound.edit',id=cid,name=stem+'乙',description='说明B',expectedName=stem)
        assert out['verifiedInWpf'] and out['name']==stem+'乙'
        assert created['definitionSha256']!=out['definitionSha256']
        await saved_compound("compound.edit",out)
        out=await invoke('compound.delete',id=cid,expectedName=stem+'乙')
        assert out['verifiedInWpf'] and out['deleted']
        await run('compound.edit','online_invoke',dict(id=cid,name=stem+'丙'),True)
    async def scripts():
        await read('script.list')
        name='Lua'+unique
        r=await invoke('script.create',folderId='2',name=name)
        assert r['observed'] and r['id']
        sid=r['id']
        assert (await read('script.get',id=sid))['name']==name
        assert (await invoke('script.rename',id=sid,name=name+'b'))['observed']
        f=await invoke('folder.create',category='69',parentId='1',name='脚本'+unique)
        assert (await invoke('script.move',id=sid,folderId=f['id']))['observed']
        path=gil.parent/'external_lua_file'
        path.mkdir(exist_ok=True)
        (path/'mcp.lua').write_bytes(b'-- test only\n')
        await run('script.path','online_invoke',dict(id=sid,path='../mcp.lua'),True)
        assert (await invoke('script.path',id=sid,path='mcp.lua'))['observed']
        old=await read('script.get',id=sid)
        assert old['sourceAvailable'] and old['source']=='-- test only\n',old
        kw=dict(id=sid,source='-- updated\n',expectedSourceSha256=old['sourceSha256'])
        written=await invoke('script.write',**kw)
        assert written['externalFileSaved'] and (path/'mcp.lua').read_bytes()==b'-- updated\n'
        assert (gil.parent/written['backup']).read_bytes()==b'-- test only\n'
        await run('script.write','online_invoke',kw,True)
        assert (await read('script.get',id=sid))['source']=='-- updated\n'
        previous=await read('script.read',id=sid)
        assert previous['source']!='-- updated\n'
        trace=tmp/'host.err'
        start=trace.stat().st_size
        assert (await invoke('script.reload',id=sid))['submitted']
        for _ in range(50):
            await asyncio.sleep(.15)
            if b' recv 1028 ' in trace.read_bytes()[start:] and b'-- updated\n' in gil.read_bytes():break
        else:raise AssertionError("script reload not confirmed in the saved level")
        current=await read('script.read',id=sid)
        assert current['source']=='-- updated\n' and current['path']=='mcp.lua'
        print("PASS external file -> 1028 -> saved script contents",flush=True)
        assert (await invoke('script.path',id=sid,path=''))['observed']
        assert (await invoke('script.delete',id=sid,expectedName=name+'b'))['observed']
    async def watch():
        await invoke('ui.open',resource='logs')
        await asyncio.sleep(1)
        client=(await read('graph.list',family='20002'))['graphs']
        other=dict(family='20002',id=client[0]['id']) if client else g
        trace=tmp/'host.err'
        for ids,enabled,scripts in (([g],True,False),([other],True,True),([],True,False),([],False,False),([g],True,False)):
            settings=await read('debug.watch.live')
            req=dict(settingsRevision=settings['settingsRevision'],graphs=ids,enabled=enabled,includeClientScripts=scripts)
            start=trace.stat().st_size
            r=await invoke('debug.watch.set',**req)
            assert r['observed'],r
            if r['submitted']:
                for _ in range(40):
                    await asyncio.sleep(.15)
                    if b' recv 3001 ' in trace.read_bytes()[start:]:break
                else:raise AssertionError("no new watch packet")
            live=await read('debug.watch.live')
            saved=await read('debug.watch.get')
            for key in ('enabled','server','client','includeClientScripts'):
                assert live[key]==saved[key]==r['requested'][key],(key,live,saved,r)
            assert live['serverCount']==len(live['server']) and live['clientCount']==len(live['client'])
            assert saved['source']=='sidecar'
            print('PASS watch',ids,enabled,scripts,flush=True)
    async def canvas():
        await invoke('ui.open',**g)
        now=await read('graph.capture',**g)
        n=dict(**g,nodeId="13251")
        add=dict(**n,definitionKeyBase64=definition(1),position=dict(x=222,y=345))
        await run('node.instantiate','online_query',add,True)
        p=await invoke('node.instantiate',**add,preview=True)
        assert p['wouldChange'] and not p['changed'] and p['sha256']==now['sha256']
        x=await invoke('node.instantiate',**add,expectedCanvasSha256=now['sha256'])
        assert x['changed']
        state=(await read('graph.introspect',**g,nodeIds=[n['nodeId']]))['nodes']
        assert len(state)==1 and state[0]['position']==add['position'],state
        await run('node.remove','online_invoke',dict(**n,expectedCanvasSha256=now['sha256']),True)
        await invoke('pin.set',**n,index=0,value='测试文本',valueType='string')
        pins=(await read('pin.list',**n,view='live'))['items']
        assert any(p.get('value')=='测试文本' for p in pins),pins
        await invoke('graph.undo',**g)
        assert (await read('graph.capture',**g))['sha256']==x['sha256']
        await invoke('graph.redo',**g)
        assert any(p.get('value')=='测试文本' for p in (await read('pin.list',**n,view='live'))['items'])
        await invoke('node.remove',**n)
        assert (await read('graph.capture',**g))['sha256']==now['sha256']
    async def batch():
        await invoke("ui.open",**g)
        start=await read("graph.capture",**g)
        def step(op,**args):return {"operation":op,"arguments":args}
        nodes=['13242','13243']
        changes=[step("node.instantiate",nodeId=n,definitionKeyBase64=definition(1),
                      position=dict(x=pos*530,y=1100)) for pos,n in enumerate(nodes)]
        ports={"from":dict(nodeId=nodes[0],kind=2,index=0),"to":dict(nodeId=nodes[1],kind=1,index=0)}
        changes+=[step("pin.set",nodeId=nodes[0],valueType="string",index=0,value="同图批量"),
                  step("edge.link",**ports)]
        await run('graph.edit','online_graph_edit',dict(**g,changes=changes+[changes[0]]),True)
        assert start['sha256']==(await read('graph.capture',**g))['sha256']
        applied=await run('graph.edit','online_graph_edit',dict(**g,changes=changes))
        assert applied['changed'] and applied['historyAfter']==applied['historyBefore']+1
        await invoke('graph.undo',**g)
        assert (await read('graph.capture',**g))['sha256']==start['sha256']
        await invoke('graph.redo',**g)
        assert (await read('graph.capture',**g))['sha256']==applied['sha256']
        doc=await read("graph.get",graph=g,nodeIds=nodes)
        out=next(pin for n in doc['items'] for pin in n['pins'] if pin['links'])
        wire=dict(**g,nodeId=nodes[0],pinKeyBase64=out['keyBase64'],linkBase64=out['links'][0]['linkBase64'])
        assert (await invoke('edge.disconnect',**wire))['changed']
        assert (await invoke('edge.connect',**wire))['changed']
        assert (await invoke('edge.unlink',**g,**ports))['changed']
        assert (await invoke('edge.link',**g,**ports))['changed']
        marker=('同图批量'+unique)
        out=await invoke('pin.set',**g,nodeId=nodes[0],index=0,valueType='string',value=marker,save=True)
        assert out['saveRequested'] and not out['saved'],out
        for _ in range(100):
            try:
                if marker.encode() in gil.read_bytes():break
            except PermissionError:
                # The writer holds an exclusive handle during the commit.
                pass
            await asyncio.sleep(.1)
        else:raise AssertionError("1014 not persisted")
        await asyncio.sleep(.45)
        assert any(p.get('value')==marker for p in (await read('pin.list',**g,nodeId=nodes[0],view='saved'))['items'])
        print("MCP -> WPF -> TCP -> GIL verified",flush=True)
        args.reload_marker=marker
    async def extract():
        await invoke("ui.open",**g)
        await invoke('node.instantiate',**g,nodeId='13240',definitionKeyBase64=definition(1))
        e=await invoke('compound.extract',**g,nodeIds=['13240'],name='提取'+unique,description='提取测试')
        assert e['verifiedInWpf'] and any(n['definition']['id']==e['id'] for n in
            (await read('graph.introspect',**g,limit=500))['nodes'])
        await saved_compound("compound.extract",e)
    async def client_graph():
        row=(await read('graph.list',family='20002'))['graphs'][0]
        key=dict(family='20002',id=row['id'])
        await invoke('ui.open',**key)
        n=dict(**key,nodeId='13249')
        await invoke('node.instantiate',**n,definitionKeyBase64=definition(200016,20002))
        await invoke('pin.set',**n,index=1,value='客户端文本')
        data=(await read('pin.list',**n,view='live'))['items']
        pin=next(p for p in data if p.get('value')=='客户端文本')
        await invoke('pin.reset',**n,pinKeyBase64=pin['pinKeyBase64'])
        assert not any(p.get('value')=='客户端文本' for p in (await read('pin.list',**n,view='live'))['items'])
        await invoke('node.remove',**n)
    async def records():
        from archive import message,only,values
        from online_mcp import call,reads
        await invoke('ui.open',**g)
        capture=await read('graph.capture',**g)
        body=base64.b64decode(capture['nativeGraphBase64'])
        used={only(row,1) for row in values(body,3)}
        node_id=next(i for i in range(1,len(used)+2) if i not in used)
        n=dict(**g,nodeId=str(node_id))
        await invoke('node.instantiate',**n,definitionKeyBase64=definition(1))
        original=(await read('graph.get',graph=g,nodeIds=[n['nodeId']]))['items'][0]
        # Drop all f4 pins from a fresh, unlinked node without guessing any
        # private pin keys. The editor can normalize empty pins back out of
        # the serialized canvas, so verify the projection before WPF decode.
        sparse=base64.b64decode(original['recordBase64'])
        for pin in values(sparse,4):
            encoded=message(4,pin)
            assert sparse.count(encoded)==1
            sparse=sparse.replace(encoded,b'',1)
        assert not values(sparse,4) and only(sparse,1)==node_id
        ctx=reads.Query(call,pid,target['session'])
        empty=body+message(3,sparse)
        spec=dict(**n,kind=3,index=0)
        projected=ctx.run_reader(dict(action='graph.project',session=target['session'],
            nativeGraphBase64=base64.b64encode(empty).decode(),
            changes=[dict(operation='pin.add',arguments=spec)]))['data']
        graph=base64.b64decode(projected['nativeGraphBase64'])
        inserted,=(row for row in values(graph,3) if only(row,1)==node_id)
        slot=only(inserted,4)
        assert only(only(slot,1),1)==only(only(slot,2),1)==3
        assert not values(only(slot,2),2) or only(only(slot,2),2)==0
        assert graph!=empty
        print('verified pin.add projection: 0 -> 1 data input',flush=True)
        await invoke('node.replace',**n,recordBase64=base64.b64encode(sparse).decode())
        added=await invoke('pin.add',**spec)
        print('pin.add WPF changed',added['changed'],flush=True)
        await invoke('pin.set',**n,index=0,valueType='string',value='补建'+unique)
        assert any(p.get('value')=='补建'+unique for p in
                   (await read('pin.list',**n,view='live'))['items'])
        record=(await read('graph.get',graph=g,nodeIds=[n['nodeId']]))['items'][0]['recordBase64']
        await invoke('node.remove',**n)
        await invoke('node.add',**n,recordBase64=record)
        await invoke('node.move',**n,position=dict(x=536,y=500))
        assert (await invoke('node.replace',**n,recordBase64=record))['changed']
        graph64=base64.b64encode(message(1,base64.b64decode(capture['nativeGraphBase64']))).decode()
        assert (await invoke('graph.replace',**g,recordBase64=graph64))['changed']
        assert (await read('graph.capture',**g))['sha256']==capture['sha256']
        signals=(await read('signal.list'))['signals']
        if signals:
            await invoke('signal.place',**n,role='sender',name=signals[0]['name'],position=dict(x=890,y=220))
            await invoke('node.remove',**n)
    async def properties():
        row=(await read('graph.list',family='20001'))['graphs'][0]
        key=dict(family='20001',id=row['id'])
        await invoke('ui.open',**key)
        await invoke('graph.properties.set',**key,filterInterval=5.5)
        props=await read('graph.properties.get',**key,view='live')
        assert props['filterInterval']==5.5,props
    async def variables():
        from archive import only,values,message,number
        sample=next((x for entry in values(only(gil.read_bytes()[20:-4],10),1)
                     for x in values(only(entry,1),6) if values(x,3)==[6] and len(values(x,2))==1),None)
        if sample is None:
            # Minimal server string declaration: type 6 and typed empty value.
            kind=number(1,1)+message(100,number(1,6))
            value=number(1,5)+message(4,kind)+message(105,b'')
            sample=message(2,b'v')+number(3,6)+message(4,value)+number(7,6)+number(8,6)
        def renamed(raw,label):
            field=message(2,only(raw,2))
            assert raw.count(field)==1
            return base64.b64encode(raw.replace(field,message(2,label.encode()),1)).decode()
        await invoke('ui.open',**g)
        start=(await read('graph.get',graph=g))['variables']
        index=len(start)
        before,after='变量甲'+unique,'变量乙'+unique
        assert (await invoke('variable.add',**g,recordBase64=renamed(sample,before)))['changed']
        live=(await read('graph.get',graph=g))['variables']
        assert live[:index]==start and len(live)==index+1
        current=base64.b64decode(live[index])
        assert only(current,2).decode()==before
        updated=renamed(current,after)
        assert (await invoke('variable.replace',**g,index=index,recordBase64=updated))['changed']
        assert (await read('graph.get',graph=g))['variables']==start+[updated]
        await invoke('graph.undo',**g)
        assert (await read('graph.get',graph=g))['variables']==live
        await invoke('graph.redo',**g)
        assert (await read('graph.get',graph=g))['variables']==start+[updated]
        assert (await invoke('variable.remove',**g,index=index))['changed']
        assert (await read('graph.get',graph=g))['variables']==start
    async def backup():
        snapshot=await invoke('backup.create',expectedRevision=fingerprint(gil)[0],label='隔离验证')
        info=await read('backup.get',id=snapshot['id'])
        assert info['revision']==snapshot['revision']==fingerprint(gil)[0]
    async def assets():
        catalog=await read('asset.catalog')
        row,=catalog['files']
        req=dict(package=row['name'],sha256=row['sha256'],catalogRevision=catalog['catalogRevision'])
        r=await invoke('asset.import.open',**req)
        assert r['preview'] and not r['submitted'] and len(r['items'])>0,r
        opened=await invoke('asset.import.open',**req,preview=False,index=r['items'][0]['index'])
        assert opened['opened'] and not opened['submitted']
    await test("backup",backup)
    await test("folders",folders)
    await test("signals",signals)
    await test("scripts",scripts)
    await test("compounds",compounds)
    await test("watch",watch)
    await test("canvas",canvas)
    await test("batch",batch)
    await test("extract",extract)
    await test("client",client_graph)
    await test("records",records)
    await test("properties",properties)
    await test("variables",variables)
    if args.asset:await test("assets",assets)
    if failed:raise AssertionError(failed)

async def main(args):
    from mcp.client import Client
    from mcp.client.stdio import StdioServerParameters
    mcp=args.bundle/'TCP平台/MCP'
    sys.path[:0]=[str(mcp),str(mcp.parent)]
    params=StdioServerParameters(command=sys.executable,args=["-I","-B","-X","utf8",str(mcp/'online_mcp.py')])
    original=fingerprint(args.level)
    ident=sample_info(args.level)[0]
    with tempfile.TemporaryDirectory(prefix="online-edit-") as td:
        tmp=Path(td)
        gil=tmp/'123456/Beyond_Local_Save_Level'/ident/(ident+'.gil')
        gil.parent.mkdir(parents=True)
        shutil.copyfile(args.level,gil)
        if args.asset:
            (tmp/'Beyond_Local_Export').mkdir()
            shutil.copyfile(args.asset,tmp/'Beyond_Local_Export/GraphTest.gia')
        try:
            async with Client(params,mode="2026-07-28",read_timeout_seconds=130) as client:
                with fixture(args,tmp,gil) as pid:
                    await exercise(args,client,tmp,gil,pid)
                if getattr(args,"reload_marker",None) and args.reopen:
                    second=tmp/'reopened'
                    dest=second/gil.relative_to(tmp)
                    dest.parent.mkdir(parents=True)
                    shutil.copyfile(gil,dest)
                    with fixture(args,second,dest) as pid:
                        await exercise(args,client,second,dest,pid)
        finally:
            assert fingerprint(args.level)==original
    print("PASS online native edits, original unchanged")

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument('--bundle',type=Path,required=True)
    parser.add_argument('--level',type=Path,required=True)
    parser.add_argument('--graph',required=True)
    parser.add_argument('--only')
    parser.add_argument('--asset',type=Path)
    parser.add_argument('--reopen',action='store_true')
    parser.add_argument('--without-local',action='store_true')
    options=parser.parse_args()
    options.bundle=options.bundle.resolve()
    options.level=options.level.resolve()
    asyncio.run(main(options))
