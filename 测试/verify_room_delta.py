"""Measure literal bytes and reconstructed bytes. No live game or editor is needed."""
import hashlib
from pathlib import Path
import struct
import sys
import tempfile
import uuid
from contextlib import ExitStack
sys.path.insert(0,str(Path(__file__).resolve().parent))
from verify_room import instance,until,original,SHARED,TARGET,values,only,num,m,n,pipe_call

def sample():
    raw=original()
    content=only(only(values(only(raw[20:-4],10),1)[0],1),1)
    definition=n(1,10001)+n(2,20000)+n(3,22000)+n(5,92)
    def node(i):
        return m(3,n(1,i)+m(2,definition)+m(3,definition)+struct.pack('<BfBf',45,i,53,7))
    graph=m(1,m(1,m(1,content)+m(2,b'large')+b''.join(node(i) for i in range(1,1201))))
    root=n(1,777)+m(2,b'RoomTest')+m(6,only(raw[20:-4],6))+m(10,graph)
    return struct.pack('>5I',len(root)+20,1,806,2,len(root))+root+struct.pack('>I',1657)

def run(exe,tmp):
    with ExitStack() as stack:
        def new(label):
            file=tmp/label/'1/Beyond_Local_Save_Level/777/777.gil'
            file.parent.mkdir(parents=True)
            file.write_bytes(sample())
            return stack.enter_context(instance(exe,file))
        host,lobby=new('host'),new('lobby')
        room=host.room('host',address='127.0.0.1',name='test',port=0,mode='limited',selected=[TARGET])
        join=lobby.room('prepare',invitation=room['invitation'],folder=str(tmp/'incoming'),name='guest')
        guest=stack.enter_context(instance(exe,Path(join['file']),join['resume']))
        until('joined',lambda:guest.room('state')['members']==2)
        # Two distant edits within the same revision. A single contiguous
        # splice would re-send almost the entire middle of this graph.
        edits=[dict(operation='node.move',arguments=dict(family='20000',id=str(SHARED),
            nodeId=str(i),position=dict(x=i+17,y=7))) for i in (2,1199)]
        before=guest.room('state')
        result=pipe_call(host.sid,'transaction',changes=edits,expectedRevision=hashlib.sha256(host.file.read_bytes()).hexdigest(),
                         requestId=uuid.uuid4().hex,preview=False)
        assert result['status']=='ok',result
        until('converged',lambda:guest.coords()[SHARED]==host.coords()[SHARED])
        until('counters',lambda:guest.room('state')['skipped']>before['skipped'])
        after=guest.room('state')
        copied=after['skipped']-before['skipped']
        sent=after['transferred']-before['transferred']
        assert 0<sent<copied//10 and copied>30000,(sent,copied)
        print('PASS large graph: 1200 nodes, 2 edits, literal bytes',sent,'reused bytes',copied)
        guest.move(630,741)
        result=guest.room('stop')
        assert result['finished'] and not result['forced'] and host.coords()[SHARED][629]==741
        assert host.room('stop')['finished']
        print('PASS final local edit and acknowledged guest departure')

if __name__=='__main__':
    if not __debug__:raise RuntimeError('Assertions required')
    with tempfile.TemporaryDirectory(prefix='Delta-') as folder:
        run(Path(sys.argv[1]).resolve(strict=True),Path(folder))
