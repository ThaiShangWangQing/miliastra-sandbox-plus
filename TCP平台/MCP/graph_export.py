"""Write external graph files from the WPF serializer's current graph record."""
import argparse
import base64
import json
from pathlib import Path
import struct
import sys
import time

sys.path[:0]=[str(Path(__file__).resolve().parent),str(Path(__file__).resolve().parent.parent)]
from archive import fields, values, only, message, number
from editor_host import node_info, num, wire_fields

CATEGORIES={20000:9,20001:10,20002:11,20003:22,20005:46,20007:51,20008:52,20009:53}
def graph_key(header):
    family=num(header,2)
    if family not in CATEGORIES:raise ValueError(f"未知图族 {family}")
    return (5,0,num(header,5)) if family in (20000,20003,20005) else (1,3,num(header,5))

def asset_key(key):
    kind,sub,id_=key
    return number(2,kind)+(number(3,sub) if sub else b"")+number(4,id_)

def references(record,path):
    records=[record]
    for tag in path[:-1]:
        records=[v for r in records for v in values(r,tag) if isinstance(v,bytes)]
    return [v for r in records for v in values(r,path[-1]) if isinstance(v,int) and v]

def documents(level,graph):
    section=only(level,10)
    graph_rows={graph_key(only(only(r,1),1)):r for tag in (1,4) for r in values(section,tag)
                if num(only(only(r,1),1),2) in CATEGORIES}
    defs={};templates={};compound={};struct_defs={};signals={}
    for row in values(section,2):
        node=only(row,1);head=only(node,4);key=(23,0,num(only(head,1),5));defs[key]=row
        meta=next(iter(values(node,107)),b"");op=num(meta,1)
        if op==1000:
            for impl in values(head,4):compound[graph_key(impl)]=key
        if op in (1003,1004,1005):
            ref=(1,15,num(only(meta,{1003:104,1004:105,1005:106}[op]),1))
            struct_defs.setdefault(ref,[]).append(key)
        if op in (1001,1002,1006):
            name=only(only(meta,{1001:101,1002:102,1006:108}[op]),1)
            signals.setdefault(name,[]).append(key)
    for row in values(section,6):
        for v in values(row,1):templates[(1,15,num(v,1))]=row
    main=graph_key(only(graph,1))
    graph_rows[main]=message(1,graph)
    pending=[main];out={}
    while pending:
        key=pending.pop()
        if key in out:continue
        refs=set();name=b""
        if key in graph_rows:
            row=graph_rows[key];g=only(row,1);hdr=only(g,1)
            tag=13;category=CATEGORIES[num(hdr,2)];name=next(iter(values(g,2)),b"")
            if key in compound:refs.add(compound[key])
            for n in values(g,3):
                refs.update((1,15,v) for v in references(n,[10,100,1]))
                for slot in (2,3):
                    for h in values(n,slot):
                        if num(h,3)==22001:refs.add((23,0,num(h,5)))
                for pin in values(n,4):
                    if num(pin,4)==18:
                        refs.update((1,3,v) for v in references(pin,[3,101,1]) if (1,3,v) in graph_rows)
                    if num(pin,4)==26:
                        for path in ([3,110,2,4,100,100,1],[3,110,5,100,1,101,1]):
                            refs.update((1,15,v) for v in references(pin,path))
            for variable in values(g,7):
                refs.update((1,15,v) for v in references(variable,[1,100,1]))
                for slot in (100,101,102,103,106):
                    refs.update((1,15,v) for v in references(variable,[3,slot,4,102,1,104,2]))
        elif key in defs:
            row=defs[key];n=only(row,1);head=only(n,4);meta=only(n,107)
            op=num(meta,1);tag=14;category=14 if op==1001 else 12
            for h in values(head,2):
                if num(h,3)==22001:refs.add((23,0,num(h,5)))
            if op==1000:refs.update(graph_key(h) for h in values(head,4))
            if op in (1001,1002,1006):
                signal=only(only(meta,{1001:101,1002:102,1006:108}[op]),1)
                refs.update(signals[signal])
            if op in (1003,1004,1005):refs.add((1,15,num(only(meta,{1003:104,1004:105,1005:106}[op]),1)))
            for slot in (100,101,102,103,106):
                for pin in values(n,slot):
                    for typ in values(pin,4):
                        for ref in values(typ,104):refs.add((1,15,num(ref,2)))
            name=next(iter(values(n,200)),b"")
        elif key in templates:
            row=templates[key];tag=22;category={0:29,2:33}[num(only(row,1),2)];refs.update(struct_defs.get(key,[]))
        else:raise ValueError(f"关卡缺少依赖资源 {key}")
        refs.discard(key)
        out[key]=message(1,asset_key(key))+b"".join(message(2,asset_key(ref)) for ref in sorted(refs))+(
            message(3,name) if name else b"")+number(5,category)+message(tag,message(1,row))
        pending.extend(sorted(refs,reverse=True))
    return main,out

def export(level_file,graph,fmt,file,filename):
    header=only(graph,1);name=next(iter(values(graph,2)),b"").decode("utf8")
    if fmt=="json":
        body={"format":"BeyondEditor.Graph","version":1,"name":name,"family":num(header,2),"id":num(header,5),
              "nodes":[node_info(n) for n in values(graph,3)],"comments":[wire_fields(c) for c in values(graph,5)],
              "variables":[wire_fields(v) for v in values(graph,6)],"nativeGraphBase64":base64.b64encode(graph).decode()}
        file.write_bytes(json.dumps(body,ensure_ascii=False,indent=2,allow_nan=False).encode("utf8"))
        return
    level=level_file.read_bytes()[20:-4];main,docs=documents(level,graph)
    acct=next((p.parent.name for p in level_file.parents if p.name=="Beyond_Local_Save_Level"),"")
    owner=int(acct) if acct.isascii() and acct.isdecimal() else num(level,39)
    lid=num(level,1) or int(level_file.stem)
    stamp=f"{owner}-{int(time.time())}-{lid}-\\{filename}".encode()
    version=next(iter(values(level,43)),b"7.2.0")
    body=b"".join(message(1 if key==main else 2,doc) for key,doc in docs.items())+message(3,stamp)+message(5,version)
    file.write_bytes(struct.pack(">5I",len(body)+20,1,806,3,len(body))+body+struct.pack(">I",1657))

if __name__=="__main__":
    p=argparse.ArgumentParser()
    if len(sys.argv)>=4 and sys.argv[1] in ("destinations","duplicate","copy-revision"):
        from editor_host import sessions, pipe_call, checked
        import uuid
        operation,path,pid=sys.argv[1:4]
        session,=[s for s in sessions() if s["pid"]==int(pid) and Path(s["levelPath"])==Path(path)]
        g=sys.stdin.buffer.read();header=only(g,1);family=num(header,2)
        if num(header,3)!=21001:raise ValueError("当前类型不支持另存为普通节点图")
        if operation=="copy-revision":
            print(session["revision"]);sys.exit(0)
        if operation=="destinations":
            category={20000:4,20001:13,20002:14,20003:15,20005:20,20007:58,20008:59,20009:60}[family]
            b=Path(path).read_bytes()[20:-4];cat=next(c for c in values(only(b,6),1) if num(c,1)==category)
            rows=[];selected=None
            def walk(item,parent):
                global selected
                label=next(iter(values(item,1)),b"").decode()
                name=parent+("本分类根目录" if not parent and label=="root" else label)
                rows.append({"id":str(num(item,3)),"name":name})
                if any(num(entry,2)==num(header,5) for entry in values(item,5)):selected=str(num(item,3))
                for child in values(item,4):walk(child,name+" / ")
            for slot in (2,3):
                for item in values(cat,slot):walk(item,"")
            print(json.dumps({"folders":rows,"selected":selected,"revision":session["revision"]}))
        else:
            rev,folder,name=sys.argv[4:7]
            reply=checked(pipe_call(session["instance"],"transaction",requestId=uuid.uuid4().hex,expectedRevision=rev,
                changes=[{"operation":"graph.duplicate","arguments":{"recordBase64":base64.b64encode(g).decode(),"folderId":folder,"name":name}}]))
            print(reply["data"]["results"][0]["id"])
        sys.exit(0)
    if len(sys.argv)==3 and sys.argv[1]=="list":
        section=only(Path(sys.argv[2]).read_bytes()[20:-4],10)
        entries=[]
        for row in values(section,1):
            g=only(row,1);h=only(g,1)
            entries.append({"name":next(iter(values(g,2)),b"").decode(),"key":[num(h,i) for i in range(1,6)]})
        print(json.dumps(entries,ensure_ascii=True));sys.exit(0)
    p.add_argument("format",choices=["json","gia"]);p.add_argument("level",type=Path)
    p.add_argument("output",type=Path);p.add_argument("filename")
    a=p.parse_args();export(a.level,sys.stdin.buffer.read(),a.format,a.output,a.filename)
