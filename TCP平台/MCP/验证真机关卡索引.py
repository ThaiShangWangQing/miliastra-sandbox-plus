"""Read a selected real level using the offline service's normal TCP handshake."""
import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import shutil
import tempfile
from level_index import index_levels
from editor_host import HOST
from archive import message, only, values, number

XOR=bytes(i^234 for i in range(256))
def packet(cmd,body=b""):
    return struct.pack(">IHHI",len(body)+10,0x656,cmd,len(body))+body.translate(XOR)+b"\x06\x66"
def signature(path):
    with path.open("rb") as f:return hashlib.file_digest(f,"sha256").hexdigest()
def record_hashes(folder):
    result=Counter()
    for f in folder.glob("*.gia"):
        b=f.read_bytes();result[hashlib.sha256(b[8:8+int.from_bytes(b[4:8],"big")]).hexdigest()]+=1
    return result

def verify_linked_save(path,exe,env):
    def rows(p):return values(only(p.read_bytes()[20:-4],50),1)
    row=next(r for r in rows(path) if next(iter(values(r,3)),b""))
    rel=Path(only(row,3).decode())
    assert not rel.is_absolute() and ".." not in rel.parts
    original=path.parent/"external_lua_file"/rel
    before=signature(original)
    with tempfile.TemporaryDirectory(prefix="beyond-script-check-") as tmp:
        folder=Path(tmp)/path.parent.parent.parent.name/"Beyond_Local_Save_Level"/path.stem
        folder.mkdir(parents=True);clone=folder/path.name;shutil.copy2(path,clone)
        file=folder/"external_lua_file"/rel;file.parent.mkdir(parents=True)
        new=original.read_bytes()+b"\n-- offline linked-script acceptance\n"
        file.write_bytes(new)
        with subprocess.Popen([exe,clone,"0"],env=env,stdout=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW) as proc:
            try:
                with socket.create_connection(("127.0.0.1",int(proc.stdout.readline())),timeout=40) as sock,sock.makefile("rb") as reader:
                    sock.sendall(packet(1001)+packet(1028,message(1,message(1,row)))+packet(1025,number(5,1)))
                    while True:
                        n=int.from_bytes(reader.read(4),"big");assert 10<=n<=67108864
                        frame=reader.read(n)
                        if int.from_bytes(frame[2:4],"big")==1025:break
                saved=next(r for r in rows(clone) if only(r,1)==only(row,1))
                assert only(saved,5)==new
            finally:proc.terminate();proc.wait()
    assert signature(original)==before
    return {"command":1028,"copyEmbeddedBytes":len(new),"originalLuaUnchanged":True}

def verify(uid,level,linked_save=False):
    index=index_levels()
    account,=[a for a in index["accounts"] if a["uid"]==uid]
    entry,=[e for e in account["levels"] if e["levelId"]==level]
    path=Path(entry["levelPath"]);before=signature(path)
    root=Path(index["root"]);base=root/uid
    logs=record_hashes(base/"Beyond_Debug_Log");reports=record_hashes(base/"Beyond_Performance_Report")
    bundle=Path(__file__).resolve().parents[2]
    env=dict(os.environ,DOTNET_ROOT_X64=str(bundle/"运行环境/dotnet"))
    exe=HOST/"bin/r3.17/NativeSession.exe"
    with subprocess.Popen([exe,path,"0"],env=env,stdout=subprocess.PIPE,stdin=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        try:
            port=int(proc.stdout.readline())
            assets=set();scripts=[];actual_logs=Counter();actual_reports=Counter()
            with socket.create_connection(("127.0.0.1",port),timeout=40) as sock,sock.makefile("rb") as reader:
                sock.sendall(packet(1001)+packet(1025,number(5,1)))
                seen_context=False;ack=False
                while not (ack and actual_reports==reports):
                    n=int.from_bytes(reader.read(4),"big")
                    assert 10<=n<=67108864
                    frame=reader.read(n);magic,cmd,length=struct.unpack(">HHI",frame[:8])
                    assert magic==0x656 and frame[-2:]==b"\x06\x66"
                    body=frame[8:-2].translate(XOR)
                    if cmd==1022:
                        ctx=only(body,1)
                        assert only(ctx,2)==int(level) and only(ctx,4)==int(uid)
                        for field,p in [(3,root/"Beyond_Local_Export"),(10,path.parent/"external_lua_file"),(11,base/"Beyond_Debug_Log")]:
                            assert Path(only(ctx,field).decode())==p
                        seen_context=True
                    if cmd==1017:
                        for g in values(body,1):
                            for d in values(g,3):
                                for w in values(d,30):
                                    rec=only(w,1)
                                    for link in values(rec,3):
                                        if not link:continue
                                        name=link.decode().replace("\\","/")
                                        f=path.parent/"external_lua_file"/name
                                        embedded=next(iter(values(rec,5)),b"")
                                        scripts.append({"link":name,"exists":f.is_file(),"bytes":f.stat().st_size if f.is_file() else None,
                                            "matchesEmbedded":f.is_file() and f.read_bytes()==embedded})
                    if cmd==1020:
                        assets.update(only(row,3).decode() for row in values(body,1))
                    if cmd==3006:actual_logs[hashlib.sha256(body).hexdigest()]+=1
                    if cmd==1025:ack=True
                    if cmd==1026:actual_reports[hashlib.sha256(body).hexdigest()]+=1
                assert seen_context and actual_logs==logs
                packages={f.stem for f in (root/"Beyond_Local_Export").glob("*.gia")}
                assert assets==packages,(assets,packages)
        finally:proc.terminate();proc.wait()
    sync=verify_linked_save(path,exe,env) if linked_save else None
    assert signature(path)==before
    return dict(uid=uid,level=level,name=entry["name"],accounts={a["uid"]:len(a["levels"]) for a in index["accounts"]},
                context1022Verified=True,packages1020=sorted(assets),scripts=scripts,logs3006=sum(logs.values()),
                reports1026=sum(reports.values()),allLogPayloadsByteExact=True,unchangedSHA256=before,linkedSaveTest=sync)

if __name__=="__main__":
    p=argparse.ArgumentParser();p.add_argument("uid");p.add_argument("level");p.add_argument("--report",type=Path)
    p.add_argument("--check-lua-save",action="store_true")
    a=p.parse_args();out=json.dumps(verify(a.uid,a.level,a.check_lua_save),ensure_ascii=False,indent=2);print(out)
    if a.report:a.report.write_text(out+"\n","utf8")
