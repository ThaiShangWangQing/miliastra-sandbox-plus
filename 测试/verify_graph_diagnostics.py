"""Run with the bundled Python and path to NativeSession.exe. Uses no game files."""
from contextlib import closing
from pathlib import Path
import sys
import tempfile
import uuid

here = Path(__file__).resolve().parent
sys.path[:0] = [str(here), str(here.parent/"TCP平台/MCP"), str(here.parent/"TCP平台")]
from test_graph_families import container
from 验证信号编辑 import host, EditorPeer, digest
from editor_tools import handle
from editor_host import Failure, launch_owned, num
from archive import message as m, number as n, values, only


def doc(family, rid, name):
    header = n(1,10000) + n(2,family) + n(3,21001) + n(5,rid)
    return m(1, m(1,m(1,header) + m(2,name.encode())))


def category(cat, page, *rids):
    entries = b"".join(m(5,n(1,page)+n(2,rid)) for rid in rids)
    return m(1,n(1,cat)+m(2,n(3,1))+m(3,n(3,2)+entries))


def test(host_exe, path):
    def invoke(operation, **args):
        return handle("editor_invoke",dict(operation=operation,session=sid,arguments=args,
                                           expectedRevision=digest(path),requestId=uuid.uuid4().hex))

    graphs = doc(20010,81,"") + doc(20010,82,"valid") + doc(20002,83,"skill") + doc(29999,84,"unknown")
    folders = category(67,7400,81,82,82,83,85) + category(14,7400,82)
    path.write_bytes(container(n(1,777)+m(6,folders)+m(10,graphs)))
    before = digest(path)
    with host(host_exe, path) as sid:
        first = invoke("graph.diagnostics",pageSize=2)["data"]
        assert first["counts"] == {k:1 for k in ("EMPTY_NAME","CATEGORY_MISMATCH","FAMILY_MISMATCH",
            "MISSING_DOCUMENT","DUPLICATE_REFERENCE","UNKNOWN_FAMILY","MISSING_REFERENCE")}, first
        assert len(first["items"])==2
        second = invoke("graph.diagnostics",cursor=first["nextCursor"],pageSize=5)["data"]
        assert len(second["items"])==5 and "nextCursor" not in second
        issue = invoke("graph.diagnostics",issue="FAMILY_MISMATCH")["data"]["items"][0]
        assert issue["candidateFamilies"]==["20002"] and issue["id"]=="83"
        assert invoke("graph.diagnostics",category="67",id="85")["data"]["total"]==1
        same = launch_owned(dict(levelPath=str(path),openWpf=False))
        assert same["instance"]==sid and same["reused"] and same["warning"]
        with host(host_exe,path) as second_host:
            selected = [s for s in handle("editor_sessions",{})["data"]["sessions"] if s["instance"] in (sid,second_host)]
            assert len(selected)==2 and all(s["sameLevelHosts"]==2 and s["warning"] for s in selected)
            try:
                launch_owned(dict(levelPath=str(path),openWpf=False))
                raise AssertionError("Selected one of two hosts")
            except Failure as e:
                assert e.code=="AMBIGUOUS_SESSION"
        assert digest(path)==before

    # Restore to a version without any 67 tree: the connected peer must lose both the document and the old leaf.
    path.write_bytes(container(n(1,777)))
    initial = digest(path)
    with host(host_exe,path) as sid, closing(EditorPeer(sid)) as peer:
        backup=invoke("backup.create",label="before")["data"]["id"]
        created=invoke("graph.create",family="20010",folderId="2",name="vehicle")
        assert created["data"]["uiSync"]=="sent"
        peer.read(1017)
        assert num(only(peer.read(1010),1),1)==67
        stale=handle("editor_invoke",dict(session=sid,operation="graph.rename",requestId=uuid.uuid4().hex,
            expectedRevision=initial,arguments=dict(family="20010",id=created["data"]["results"][0]["id"],name="stale")))
        assert stale["error"]["code"]=="REVISION_CONFLICT"
        assert invoke("backup.restore",id=backup)["data"]["uiSync"]=="sent"
        peer.read(1017)
        empty=only(peer.read(1010),1)
        assert num(empty,1)==67 and not values(only(empty,3),5)
        assert digest(path)==initial
    print("PASS: directory diagnostics, pagination, shared hosts, revision guard, restore clears removed tree")


if __name__=="__main__":
    with tempfile.TemporaryDirectory() as tmp:
        test(Path(sys.argv[1]).resolve(strict=True), Path(tmp)/"777.gil")
