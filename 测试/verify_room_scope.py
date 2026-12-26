"""Integration test for limited room snapshots and edits on a real save COPY.

Use the bundled Python on Windows with an existing numeric GIL containing
ordinary graphs with custom dependencies, compound definitions and structures:
  python -B 测试/verify_room_scope.py <NativeSession.exe> <level.gil>
Only the temporary copies are modified. No game, WPF or internet required.
"""
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
import hashlib
import sys
import tempfile
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parent))
from verify_room import instance, original, until, pipe_call, num, only, values


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def edit(peer,operation,**kwargs):
    result=pipe_call(peer.sid,"transaction",expectedRevision=sha(peer.file),
                     changes=[dict(operation=operation,arguments=kwargs)],preview=False,
                     requestId=uuid.uuid4().hex)
    assert result["status"]=="ok",(operation,result.get("error"))
    return result["data"]["results"][0]


def catalog(peer):
    response=peer.room("catalog")
    entries={v["key"]:v for v in response["graphs"]}
    assert len(entries)==len(response["graphs"])
    assert all(set(v["dependencies"])<=entries.keys() for v in entries.values())
    return response["revision"],entries


def closure(entries,requested):
    pending=list(requested)
    result=set()
    while pending:
        key=pending.pop()
        if key not in result:
            result.add(key)
            pending.extend(entries[key]["dependencies"])
    return result


def script(path,sid):
    data=only(path.read_bytes()[20:-4],50)
    return next(row for row in values(data,1) if str(num(row,1))==sid)


def wait_for(label,peer,predicate):
    def validate():
        state=peer.room("state")
        if state["phase"] in ("paused","conflict"):
            raise AssertionError((label,state["status"]))
        return predicate()
    until(label,validate,seconds=35)


def verify_signal_conflict(host,guest,key,start_name):
    # A signal has one registration and four separate definitions. Independent
    # conflict decisions used to mix two signatures under a single resource.
    sender=int(key.rsplit('/',1)[1])
    def names(path):
        section=only(path.read_bytes()[20:-4],10)
        registration=next(r for r in values(only(section,5),3) if num(only(r,1),5)==sender)
        ids={num(only(registration,f),5) for f in (1,2,7,9)}
        result=[only(registration,3)]
        for record in values(section,2):
            node=only(record,1)
            if num(only(only(node,4),1),5) not in ids:continue
            meta=only(node,107)
            payload=only(meta,{1001:101,1002:102,1006:108}[num(meta,1)])
            result.append(only(payload,1))
        return result

    current=start_name
    for choice in ("remote","local"):
        left=current+"L"
        right=current+"R"
        marker="sync-"+uuid.uuid4().hex[:8]
        guest.room('chat',text=marker)
        until("tick before simultaneous signal rename",lambda:any(m["text"]==marker for m in guest.room("state")["recent"]))
        with ThreadPoolExecutor(max_workers=2) as pool:
            a=pool.submit(edit,host,'signal.rename',name=current,newName=left)
            b=pool.submit(edit,guest,'signal.rename',name=current,newName=right)
            a.result();b.result()
        until("signal group conflict",lambda:bool(host.room("state")["conflicts"]))
        item,=host.room("state")["conflicts"]
        assert item["key"]==key and left in item["local"] and right in item["remote"]
        assert names(host.file)==[left.encode()]*5 and names(guest.file)==[right.encode()]*5
        host.room("resolve",choices=[dict(id=item["id"],choice=choice)])
        current=left if choice=="local" else right
        expected=[current.encode()]*5
        until("all five signal records converge",lambda:names(host.file)==expected==names(guest.file))
        assert not host.room("state")["conflicts"]
        print("PASS atomic grouped signal decision",choice,flush=True)


def run(exe,source,folder):
    def copy(name,data,level):
        dest=folder/name/'123456'/'Beyond_Local_Save_Level'/level/(level+'.gil')
        dest.parent.mkdir(parents=True)
        dest.write_bytes(data)
        return dest
    host_file=copy("host",source.read_bytes(),source.stem)
    lobby_file=copy("lobby",original(),"777")
    suffix=uuid.uuid4().hex[:8]
    secret="Private"+suffix
    scriptname="Code"+suffix
    name="Public"+suffix
    with instance(exe,host_file) as host, instance(exe,lobby_file) as lobby:
        sid=edit(host,'script.create',folderId='2',name=scriptname)['id']
        lua="-- scope test "+suffix
        edit(host,'script.write',id=sid,source=lua)
        link=secret+".lua"
        edit(host,'script.path',id=sid,path=link)
        hidden=edit(host,'script.create',folderId='2',name=secret)['id']
        edit(host,'signal.create',name=name,parameters=[dict(name='值',type='int')])
        rev,entries=catalog(host)
        bykind=lambda kind:[k for k in entries if k.startswith(kind+'/')]
        signal=next(k for k in bykind("signal") if entries[k]["name"]==name)
        dependent=next(k for k in bykind("g") if entries[k]["dependencies"])
        compound=bykind("compound")[0]
        structure=bykind("struct")[0]
        chosen={dependent,signal,compound,structure,'s/'+sid}
        keys=closure(entries,chosen)
        if keys==chosen:
            chosen.discard(next(k for k in entries[dependent]["dependencies"] if k in chosen))
            keys=closure(entries,chosen)
        assert chosen<keys and 's/'+hidden not in keys
        options=dict(mode="limited",selected=sorted(chosen),name="owner",address="127.0.0.1",port=0)
        host.room("host",**options,confirmed=sorted(chosen),rejected=True)
        host.room("host",**options,confirmed=sorted(keys|{'s/'+hidden}),rejected=True)
        host.room("host",**options,confirmed=sorted(keys),expectedRevision="0"*64,rejected=True)
        options.update(confirmed=sorted(keys),expectedRevision=rev)
        state=host.room("host",**options)
        assert set(state["selected"])==keys
        meta=lobby.room("prepare",invitation=state["invitation"],name="guest",folder=str(folder/"received"))
        path=Path(meta["file"])
        assert path.is_relative_to(folder/"received") and meta["limited"]
        assert secret.encode() not in path.read_bytes() and not values(script(path,sid),3)
        assert only(script(path,sid),5)==lua.encode()
        with instance(exe,path,meta["resume"]) as guest:
            wait_for("limited guest",guest,lambda:guest.room("state")["members"]==2)
            _,visible=catalog(guest)
            assert set(visible)==keys,(set(visible)-keys,keys-set(visible))
            print('PASS mixed dependencies, exact scope, missing/excess/stale confirmation refused, external path stripped',flush=True)

            code="-- 文本 "+suffix
            edit(guest,'script.write',id=sid,source=code)
            wait_for("guest updated body",guest,lambda:only(script(host_file,sid),5)==code.encode())
            assert only(script(host_file,sid),3)==link.encode()
            edit(host,'script.rename',id=sid,name=scriptname+'B')
            wait_for("host renamed script",guest,lambda:only(script(path,sid),2)==(scriptname+'B').encode())
            assert not values(script(path,sid),3)
            print('PASS guest code to host, host rename to guest, original path retained',flush=True)

            newname=name+'B'
            edit(guest,'signal.rename',name=name,newName=newname)
            wait_for("guest renamed signal",guest,lambda:catalog(host)[1][signal]['name']==newname)
            edit(host,'signal.edit',name=newname,parameters=[dict(name='参数',type='string')])
            def updated():
                section=only(path.read_bytes()[20:-4],10)
                reg=next(r for r in values(only(section,5),3) if only(r,3)==newname.encode())
                return num(only(reg,4),2)==6 and only(only(reg,4),1)=='参数'.encode()
            wait_for("host signal parameters",guest,updated)
            print('PASS signal rename and parameter sync in both directions',flush=True)
            verify_signal_conflict(host,guest,signal,newname)

            # Adding a local-only resource does not change the fixed allowlist.
            private_name=secret+'2'
            edit(host,'script.rename',id=hidden,name=private_name)
            guest_secret='NotShared'+suffix
            edit(guest,'script.create',folderId='2',name=guest_secret)
            host.room('chat',text="barrier "+suffix)
            wait_for("next exchange",guest,lambda:any(m['text']=="barrier "+suffix for m in guest.room('state')['recent']))
            assert secret.encode() not in path.read_bytes()
            assert guest_secret.encode() not in host_file.read_bytes()
            assert only(script(host_file,sid),3)==link.encode()
            try:
                assert (host.room('stop'))['finished']
            except AssertionError:
                for label,peer in [('host',host),('guest',guest)]:
                    state=peer.room('state')
                    print(label,{key:state.get(key) for key in ('role','phase','status','members','drained','remoteClosing','finished','forced','receivedChanges')},flush=True)
                raise
            until("guest finished",lambda:guest.room("state")["role"]=="disconnected")
            assert guest.room("stop")["role"]==""
            print('PASS unselected scripts remain private after edits and final sync',flush=True)


if __name__=="__main__":
    if not __debug__:raise RuntimeError("Assertions required")
    exe=Path(sys.argv[1]).resolve(strict=True)
    level=Path(sys.argv[2]).resolve(strict=True)
    assert level.suffix==".gil" and level.stem.isdecimal()
    original_state=(sha(level),level.stat().st_mtime_ns)
    try:
        with tempfile.TemporaryDirectory(prefix="RoomScope-") as root:
            run(exe,level,Path(root))
    finally:
        assert original_state==(sha(level),level.stat().st_mtime_ns)
    print("PASS original unchanged")
