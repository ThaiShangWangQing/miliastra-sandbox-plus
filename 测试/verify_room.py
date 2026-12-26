"""Windows loopback integration test for independent NativeSession room peers.

Run with the bundled Python: python -B 测试/verify_room.py <NativeSession.exe>
Uses only synthetic local levels. No game, editor, external server or user saves.
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, contextmanager
import ctypes
import hashlib
import json
import msvcrt
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import time
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'TCP平台/MCP'))
from editor_host import num, only, values, pipe_call
from archive import message as m, number as n

SHARED=1073741825
PRIVATE=1073741826
TARGET=f'20000/{SHARED}'
SENTINEL=b'PRIVATE-FIELD-DO-NOT-SHARE'


def original():
    def graph(gid,name):
        key=n(1,10000)+n(2,20000)+n(3,21001)+n(5,gid)
        definition=n(1,10001)+n(2,20000)+n(3,22000)+n(5,92)
        def node(i):
            return m(3,n(1,i)+m(2,definition)+m(3,definition)+struct.pack('<BfBf',45,i,53,7))
        return m(1,m(1,m(1,key)+m(2,name)+node(1)+node(2)))
    folder=m(1,SENTINEL)+n(3,2)+b''.join(m(5,n(1,800)+n(2,gid)) for gid in (SHARED,PRIVATE))
    directories=m(1,n(1,4)+m(2,m(1,b'root')+n(3,1))+m(3,folder))
    scripts=m(1,n(1,77)+m(2,b'name')+m(5,b'-- '+SENTINEL))
    root=n(1,777)+m(2,SENTINEL)+m(6,directories)+n(39,876543)+m(50,scripts)
    root+=m(10,graph(SHARED,b'Public')+graph(PRIVATE,SENTINEL))+m(300,SENTINEL)
    return struct.pack('>5I',len(root)+20,1,806,2,len(root))+root+struct.pack('>I',1657)


def until(label,check,seconds=20):
    deadline=time.monotonic()+seconds
    while time.monotonic()<deadline:
        try:
            if check():return
        except (PermissionError,FileNotFoundError):
            # The replacement window can be observed by external read-only
            # polling on Windows. The deadline still fails a genuinely missing file.
            pass
        time.sleep(.04)
    raise AssertionError('timeout: '+label)


def local_pipe(pid,data):
    # CreateFile only opens this process's room control endpoint. Never retry
    # after any part of a mutating request has been submitted.
    win=ctypes.WinDLL("kernel32",use_last_error=True)
    create=win.CreateFileW
    create.argtypes=[ctypes.c_wchar_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_void_p,
                     ctypes.c_uint32,ctypes.c_uint32,ctypes.c_void_p]
    create.restype=ctypes.c_void_p
    name=r"\\.\pipe\Miliastra.Room."+str(pid)
    deadline=time.monotonic()+10
    while True:
        handle=create(name,0xc0000000,0,None,3,0,None)
        if handle!=ctypes.c_void_p(-1).value:break
        error=ctypes.get_last_error()
        if error not in (2,231) or time.monotonic()>=deadline:
            raise OSError(error,'Room pipe unavailable')
        time.sleep(.01)
    with os.fdopen(msvcrt.open_osfhandle(handle,os.O_RDWR|os.O_BINARY),'r+b',buffering=0) as channel:
        def receive(count):
            out=bytearray()
            while len(out)<count:
                chunk=channel.read(count-len(out))
                if not chunk:raise EOFError('Room pipe closed')
                out.extend(chunk)
            return out
        payload=json.dumps(data,ensure_ascii=False).encode()
        wire=struct.pack('<I',len(payload))+payload
        assert channel.write(wire)==len(wire)
        size,=struct.unpack('<I',receive(4))
        assert 0<size<=1048576
        return json.loads(receive(size))


class Peer:
    def __init__(self,pid,sid,file):
        self.pid,self.sid,self.file=pid,sid,file

    def room(self,command,rejected=False,**args):
        reply=local_pipe(self.pid,dict(command=command,**args))
        assert reply['ok']!=rejected,(command,reply.get('error','unexpected success'))
        return reply.get('data',{})

    def coords(self):
        raw=self.file.read_bytes()
        assert len(raw)==struct.unpack('>I',raw[:4])[0]+4
        return {num(only(g,1),5):tuple(struct.unpack('<f',only(node,5))[0] for node in values(g,3))
                for row in values(only(raw[20:-4],10),1) for g in values(row,1)}

    def move(self,node,x,gid=SHARED):
        arguments=dict(family='20000',id=str(gid),nodeId=str(node),position=dict(x=x,y=7))
        result=pipe_call(self.sid,'transaction',changes=[dict(operation='node.move',arguments=arguments)],
                         expectedRevision=hashlib.sha256(self.file.read_bytes()).hexdigest(),
                         requestId=uuid.uuid4().hex,preview=False)
        assert result['status']=='ok',result.get('error')


@contextmanager
def instance(exe,file,resume=None):
    env=dict(os.environ,BEYOND_SESSION_LOGS=str(file.parent/'testlogs'))
    for key in ('BEYOND_ROOM_RESUME','BEYOND_WPF_CONTEXT_73','BEYOND_OFFLINE_LEVEL'):
        env.pop(key,None)
    if resume:env['BEYOND_ROOM_RESUME']=resume
    before=set(os.listdir('//./pipe/'))
    proc=subprocess.Popen([exe,file,'0'],env=env,stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,
                          creationflags=subprocess.CREATE_NO_WINDOW)
    sid=None
    try:
        assert int(proc.stdout.readline())>0
        def identify():
            nonlocal sid
            for pipe in set(os.listdir('//./pipe/'))-before:
                if pipe.startswith('BeyondOfflineMcp-'):
                    candidate=pipe.removeprefix('BeyondOfflineMcp-')
                    info=pipe_call(candidate,'info')['data']
                    if info['pid']==proc.pid and Path(info['levelPath'])==file:
                        sid=candidate
                        return True
        until('MCP control',identify)
        yield Peer(proc.pid,sid,file)
    finally:
        if sid and proc.poll() is None:pipe_call(sid,'close')
        try:proc.wait(12)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(8)
            raise
        finally:proc.stdout.close()
        assert proc.returncode==0,'host did not exit normally'


def run(exe,tmp,mode):
    limited=mode=='limited'
    def sample(name):
        file=tmp/name/'123456'/'Beyond_Local_Save_Level'/'777'/'777.gil'
        file.parent.mkdir(parents=True)
        file.write_bytes(original())
        return file
    with ExitStack() as stack:
        host=stack.enter_context(instance(exe,sample('host')))
        lobby=stack.enter_context(instance(exe,sample('lobby')))
        assert not host.room('state')['role']
        host.room('chat',text='outside',rejected=True)
        assert sum(item['key'].startswith('g/') for item in host.room('catalog')['graphs'])==2
        args=dict(name='owner',address='127.0.0.1',port=0)
        host.room('host',mode='limited',selected=[],rejected=True,**args)
        host.room('host',mode='limited',selected=['20000/999'],rejected=True,**args)
        room=host.room('host',mode=mode,selected=[TARGET] if limited else None,**args)
        assert room['role']=='host' and room['limited']==limited
        invite=room['invitation']
        guests=[]
        for i in range(2):
            draft=lobby.room('prepare',name='guest'+str(i),invitation=invite,folder=str(tmp/'received'))
            file=Path(draft['file'])
            assert file.is_relative_to(tmp/'received')
            assert draft['limited']==limited
            data=file.read_bytes()
            if limited:
                assert SENTINEL not in data and not values(data[20:-4],39) and not values(data[20:-4],50)
            else:assert data==host.file.read_bytes()
            guests.append(stack.enter_context(instance(exe,file,draft['resume'])))
        first,second=guests
        peers=[host,*guests]
        until('three peers',lambda:all(p.room('state')['members']==3 for p in peers))
        host.room('chat',text='欢迎！')
        first.room('chat',text='first')
        second.room('chat',text='second')
        def lines(p):
            return {(v['sender'],v['text']) for v in p.room('state')['recent']}
        expected={('owner','欢迎！'),('guest0','first'),('guest1','second')}
        until('chat',lambda:all(expected<=lines(p) for p in peers))
        host.room('chat',text='x'*501,rejected=True)
        host.move(1,31)
        until('host to guests',lambda:all(p.coords()[SHARED]==(31,2) for p in peers))
        first.move(2,42)
        until('guest to owner and peer',lambda:all(p.coords()[SHARED]==(31,42) for p in peers))
        host.move(1,71,PRIVATE)
        host.room('chat',text='barrier')
        until('next exchange',lambda:all(('owner','barrier') in lines(p) for p in guests))
        if limited:
            for guest in guests:
                assert set(guest.coords())=={SHARED} and SENTINEL not in guest.file.read_bytes()
            assert host.coords()[PRIVATE]==(71,2)
        else:
            until('full private graph',lambda:all(p.coords()[PRIVATE]==(71,2) for p in guests))
        print('PASS',mode,'snapshot, chat and bidirectional two-guest edit',flush=True)

        def concurrent(n1,x,n2,y):
            # Start immediately after this guest receives a response to test
            # two local commits within one polling interval.
            label='barrier-'+uuid.uuid4().hex[:8]
            first.room('chat',text=label)
            until('guest tick',lambda:('guest0',label) in lines(first))
            with ThreadPoolExecutor(max_workers=2) as pool:
                a=pool.submit(host.move,n1,x)
                b=pool.submit(first.move,n2,y)
                a.result();b.result()
        concurrent(1,59,2,65)
        until('three-way merge',lambda:all(p.coords()[SHARED]==(59,65) for p in peers))
        concurrent(1,78,1,91)
        until('conflict notice',lambda:bool(host.room('state')['conflicts']))
        assert first.room('state')['role']=='guest'
        assert first.coords()[SHARED]==(91,65) and host.coords()[SHARED]==(78,65)
        until('surviving guest',lambda:second.coords()[SHARED]==(78,65))
        host.room("stop",rejected=True)
        item,=host.room('state')['conflicts']
        host.room('resolve',choices=[dict(id=item['id'],choice='remote')])
        until('accepted guest change',lambda:all(p.coords()[SHARED]==(91,65) for p in peers))
        host.move(2,107)
        stopped=host.room('stop')
        assert not stopped['role'] and stopped['finished'] and not stopped['forced']
        until('host stop',lambda:second.room('state')['role']=='disconnected')
        assert second.file.exists() and second.coords()[SHARED]==(91,107) and first.coords()[SHARED]==(91,107)
        lobby.room('prepare',invitation=invite,name='late',folder=str(tmp/'expired'),rejected=True)
        assert not first.room('stop')['role'] and not second.room('stop')['role']
        print('PASS',mode,'three-way merge, conflict isolation, retained copies and stop',flush=True)


if __name__=='__main__':
    if not __debug__:raise RuntimeError('Assertions are required')
    exe=Path(sys.argv[1]).resolve(strict=True)
    for mode in ('limited','full'):
        with tempfile.TemporaryDirectory(prefix='RoomTest-') as directory:
            run(exe,Path(directory),mode)
