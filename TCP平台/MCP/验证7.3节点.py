"""从实际 7.3 节点表创建一张临时测试图，用公开 MCP 启动 WPF 并核对保存、校验和定位。"""
import argparse,asyncio,base64,json,shutil,sys,tempfile,uuid,winreg,hashlib
from pathlib import Path
from collections import Counter
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters
HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE))
from 验证WPF画布 import digest,main

NEW=(863,864,4547,4548,4549,4550,4551,4553,4554,4555,4556,4557,4558,4559,4560,4561)

async def probe(client,args,root):
    source=args.level.resolve(strict=True)
    orig=digest(source)
    dest=root/'123456'/'Beyond_Local_Save_Level'/source.stem/source.name
    dest.parent.mkdir(parents=True)
    shutil.copyfile(source,dest)
    cat=json.loads((HERE.parents[1]/'数据/编辑器补充/node_defs.json').read_bytes())
    summary={'newIds':list(NEW),'nodes':len(cat),'original':orig}
    async def call(name,**data):
        r=await client.call_tool(name,data)
        if r.is_error:raise AssertionError((name,data.get('operation'),r.structured_content))
        return r.structured_content
    def key():return uuid.uuid4().hex
    async def op(operation,**arguments):
        v=await call('editor_attach',instance=sid)
        assert Path(v['data']['levelPath'])==dest
        result=await call('editor_invoke',session=sid,expectedRevision=v['revision'],requestId=key(),operation=operation,arguments=arguments)
        return result['data']
    for window in (False,True,False):
        opened=await call('editor_open',levelPath=str(dest),openWpf=window,requestId=key())
        sid=opened['session']
        try:
            if window:
                opened=await op('ui.open',**graph)
                print('WPF',opened,flush=True)
                assert opened['nodeCount']==len(NEW)
                for index in (1,3,16):
                    found=await op('ui.locate',**graph,nodeId=str(index))
                    assert found['nodeId']==str(index)
                result=await op('validation.open',category='risk',limit=5000)
                rows=[r for r in result['results'] if str(r['code'])=='1']
                summary['riskRows']=dict(Counter(r['status'] for r in rows))
                summary['riskSummary']=[r['detail'] for r in rows if '已完整检查' in r['detail']]
                summary['unavailableExamples']=[r['detail'] for r in rows if r['status']=='unavailable'][:3]
                print('validation',summary['riskRows'],summary['riskSummary'],summary['unavailableExamples'],flush=True)
                assert summary['riskSummary']
                jump=next((r.get('jump') for r in rows if (r.get('jump')or {}).get('nodeId')),None)
                if jump:
                    destnode=await op('validation.jump',**jump)
                    assert destnode['nodeId']==jump['nodeId']
                    summary['jump']=jump
                await op('validation.close')
                r=await op('graph.save',**graph)
                print('save',r.get('saved'),r.get('detail'),flush=True)
                summary['saveVerified']=r.get('saved',False)
                out=root/'7.3.png'
                png=await op('graph.export',**graph,destination=str(out))
                assert png['sha256']==digest(out)
                summary['pngBytes']=out.stat().st_size
                if args.image:shutil.copyfile(out,args.image)
            elif not summary.get('graph'):
                snapshot=await op('backup.create',label='7.3 节点验证')
                steps=[dict(operation='graph.create',arguments=dict(family='20000',folderId='1',name='版本节点读取测试'),bindResultAs='g')]
                for i,n in enumerate(NEW,1):
                    spec=cat[str(n)]
                    native=bytes.fromhex(spec['nativeKeys'][spec['families'].index(20000)])
                    target=dict(family='20000',id={'$ref':'g.id'},nodeId=str(i))
                    steps.append(dict(operation='node.instantiate',arguments=dict(target,definitionKeyBase64=base64.b64encode(native).decode())))
                    steps.append(dict(operation='node.move',arguments=dict(target,position=dict(x=420*((i-1)%4),y=520*((i-1)//4)))))
                tx=await call('editor_transaction',session=sid,changes=steps,expectedRevision=orig,requestId=key())
                graph={'family':'20000','id':tx['data']['results'][0]['id']}
                summary['graph']=graph;print('transaction',graph,flush=True)
            else:
                g=await call('editor_graph_get',session=sid,graph=graph,pageSize=40)
                assert len(g['data']['items'])==len(NEW)
                summary['reopened']=len(g['data']['items'])
                back=await op('backup.restore',id=snapshot['id'])
                assert back['committed'] and digest(dest)==orig
                summary['restored']=True
        finally:
            await call('editor_close',session=sid,requestId=key())
            for _ in range(90):
                await asyncio.sleep(.4)
                if not any(r['instance']==sid for r in (await call('editor_sessions'))['data']['sessions']):break
            else:raise RuntimeError('临时测试实例未正常退出')
    assert digest(source)==orig
    summary['originalUnchanged']=True
    if args.report:args.report.write_text(json.dumps(summary,ensure_ascii=False,indent=1),'utf8')
    print('reopened',summary['reopened'],'restored',summary['restored'],flush=True)
    assert summary.get('saveVerified')

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('level',type=Path)
    parser.add_argument('--report',type=Path)
    parser.add_argument('--image',type=Path)
    asyncio.run(main(parser.parse_args(), runner=probe))
