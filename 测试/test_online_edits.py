"""Contract checks for the online editor. No Windows UI needed."""
import sys
import unittest
from importlib.util import find_spec
from pathlib import Path
from unittest.mock import patch

available=sys.platform=="win32" and find_spec("mcp_types") is not None
if available:
    sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'TCP平台/MCP'))
    import online_mcp as m
    from online_mcp import edits, reads


@unittest.skipUnless(available,"requires the bundled Windows MCP runtime")
class OnlineEdits(unittest.TestCase):
    session=dict(pid=11,session='1'*32)
    graph=dict(family='20000',id='42')
    def test_no_writes_via_query(self):
        with patch.object(m,"request_pipe") as pipe:
            for op in set(m.OPERATIONS)-reads.READS:
                with self.subTest(op=op),self.assertRaises(m.Failure):
                    m.invoke("online_query",dict(**self.session,operation=op,arguments={}))
            pipe.assert_not_called()

    def test_all_edits_have_parameter_schemas(self):
        for key in set(edits.SCHEMAS)|{'graph.edit'}:
            row=m.invoke('online_describe',dict(operation=key))['data']
            self.assertFalse(row['readOnly'])
            self.assertFalse(row['inputSchema']['additionalProperties'])
            self.assertNotEqual(key,row['description'])
        self.assertFalse(m.BY_NAME['online_graph_edit']['annotations']['readOnlyHint'])

    def test_destructive_requests_require_preconditions(self):
        with patch.object(m,'request_pipe') as pipe:
            for op,kw in [
                ('graph.delete',self.graph),('folder.delete',dict(id='17',category='4')),
                ('compound.delete',dict(id='9')),('script.delete',dict(id='12')),
                ('script.write',dict(id='11',source='--new')),('backup.create',dict(label='old')),
                ('graph.duplicate',dict(folderId='1',name='n',recordBase64='abc')),
                ('compound.edit',dict(id='12',pins=[])),('script.reload',dict(id='10',path='wrong.lua'))]:
                with self.subTest(op=op),self.assertRaises(m.Failure):
                    m.invoke("online_invoke",dict(**self.session,operation=op,arguments=kw))
            pipe.assert_not_called()

    def test_invalid_batch_is_never_dispatched(self):
        node=dict(nodeId='1')
        for op,args in [('signal.create',{'name':'ok'}),('node.remove',dict(**node,save=True)),
                        ('node.remove',dict(**node,id='43')),('graph.save',{}),('graph.edit',{}),
                        ('script.write',{}),('backup.restore',{}),('node.move',{})]:
            bad=dict(**self.session,**self.graph,changes=[dict(operation=op,arguments=args)])
            with self.subTest(op=op),patch.object(m,'request_pipe') as pipe,self.assertRaises(m.Failure):
                m.invoke("online_graph_edit",bad)
            pipe.assert_not_called()
        with self.assertRaises(m.Failure):
            edits.steps(dict(**self.graph,preview=True,save=True,changes=[dict(operation="node.remove",arguments=node)]))

    def test_recheck_session_before_apply(self):
        initial=dict(**self.session,levelId='999',uid='111',online=True,savedLevelAvailable=False)
        body=b'abc'
        image=dict(**self.graph,canvas='x',nativeGraphBase64=reads.encode(body),sha256=reads.digest(body))
        actions=[]
        def call(pid,action,session,args=None):
            actions.append(action)
            if action=='session.check':
                return initial if len(actions)==1 else dict(initial,uid='222')
            if action=='graph.capture':return image
            raise AssertionError(action)
        with patch.object(reads.Query,'run_reader',return_value={'data':{}}):
            with patch('archive.values',return_value=[]),self.assertRaises(m.Failure) as exc:
                edits.change(call,11,'1'*32,'node.remove',dict(**self.graph,nodeId='9'))
        self.assertEqual(exc.exception.code,'SESSION_MISMATCH')
        self.assertEqual(actions,['session.check','graph.capture','session.check'])

if __name__=='__main__':
    unittest.main()
