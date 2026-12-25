"""Exercise late TCP saves and revision rebasing on an isolated synthetic level."""
from contextlib import closing
import hashlib
import struct
import sys
import tempfile
import uuid
from pathlib import Path

sys.path[:0] = [str(Path(__file__).resolve().parents[1]/"TCP平台/MCP")]
from 验证信号编辑 import host, EditorPeer
from editor_host import pipe_call, only, num, values
from archive import message as m, number as n

KEY = n(1,10000)+n(2,20000)+n(3,21001)+n(5,1073741825)
DEF = n(1,10001)+n(2,20000)+n(3,22000)+n(5,92)
TARGET = dict(family="20000", id="1073741825")


def graph(a,b):
    def node(i,x):
        return m(3,n(1,i)+m(2,DEF)+m(3,DEF)+struct.pack("<BfBf",45,x,53,7))
    return m(1,m(1,KEY)+m(2,b"Test")+node(1,a)+node(2,b)+m(99,b"unknown"))


def level():
    root=n(1,777)+m(10,m(1,graph(1,2)))
    return struct.pack(">5I",len(root)+20,1,0,0,len(root))+root+bytes(4)


def test(exe,path):
    def revision():
        return hashlib.sha256(path.read_bytes()).hexdigest()

    def verify(x,y):
        data=only(only(only(path.read_bytes()[20:-4],10),1),1)
        actual={num(node,1):struct.unpack("<f",only(node,5))[0] for node in values(data,3)}
        assert actual=={1:x,2:y},actual
        assert only(data,99)==b"unknown"

    def send(row):
        peer.send(1014,m(1,m(2,row)))
        peer.read(1015)

    def txn(old,node,x=None,preview=False,ident=None):
        args=dict(TARGET,nodeId=str(node))
        if x is not None:
            args["position"]=dict(x=x,y=7)
        return pipe_call(sid,"transaction",changes=[dict(operation="node.remove" if x is None else "node.move",
            arguments=args)],expectedRevision=old,preview=preview,requestId=ident or uuid.uuid4().hex)

    path.write_bytes(level())
    initial=revision()
    with host(exe,path) as sid, closing(EditorPeer(sid)) as peer:
        # AI first. A late manual save must neither move node 1 back nor lose node 2.
        assert txn(initial,1,31)["status"]=="ok"
        peer.read(1017)
        send(graph(1,42))
        verify(31,42)
        send(graph(1,42))
        verify(31,42)
        before=revision()
        send(graph(55,42))
        verify(31,42)
        assert before==revision()
        assert pipe_call(sid,"info")["data"]["lastConflict"]
        # Same peer still processes requests after rejecting a collision.
        send(graph(31,42))
        send(graph(31,73))
        verify(31,73)
    path.write_bytes(level())
    with host(exe,path) as sid, closing(EditorPeer(sid)) as peer:
        send(graph(11,2))
        verify(11,2)
        stale=txn(initial,1)
        assert stale["error"]["code"]=="EDIT_CONFLICT",stale
        verify(11,2)
        dry=txn(initial,2,22,True)
        verify(11,2)
        request=uuid.uuid4().hex
        result=txn(initial,2,22,ident=request)
        assert result["status"]=="ok" and result["data"]["rebasedFrom"]==initial,result
        assert result["revision"]==dry["data"]["candidateRevision"]
        assert txn(initial,2,22,ident=request)==result
        verify(11,22)
        refused=txn("a"*64,2,77)
        assert refused["error"]["code"]=="REVISION_CONFLICT",refused
        verify(11,22)
    print("PASS: TCP late save, manual-first rebase, conflict protection, preview and retry")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as temp:
        test(Path(sys.argv[1]).resolve(strict=True),Path(temp)/"777.gil")
