"""Run with the bundled Python. No real editor, game, account or save required."""
from importlib.util import find_spec
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


AVAILABLE = sys.platform == "win32" and find_spec("mcp_types") is not None
if AVAILABLE:
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "TCP平台/MCP"))
    import online_mcp as mcp
    from online_mcp import reads


@unittest.skipUnless(AVAILABLE, "requires Windows and the bundled MCP dependencies")
class OnlineReads(unittest.TestCase):
    def setUp(self):
        self.bind = dict(pid=123, session="a" * 32)
        self.info = dict(**self.bind, online=True, uid="42", levelId="44",
                         savedLevelAvailable=True, savedLevelPath="sample.gil")
        self.scope = (self.bind["pid"], self.bind["session"])
        self.cache = reads.Payloads()
        self.pipe = Mock(side_effect=AssertionError("unexpected WPF request"))
        self.reader = Mock(side_effect=AssertionError("unexpected native reader"))
        for p in (patch.object(reads, "PAYLOADS", self.cache),
                  patch.object(mcp, "request_pipe", self.pipe),
                  patch.object(reads.Query, "run_reader", self.reader)):
            p.start()
            self.addCleanup(p.stop)

    def reject(self, code, fn, *args):
        with self.assertRaises(mcp.Failure) as err:
            fn(*args)
        self.assertEqual(err.exception.code, code)

    def query(self, action, **args):
        return mcp.invoke("online_query", dict(self.bind, operation=action, arguments=args))

    def test_write_ui_and_export_rejected_before_connecting(self):
        for action in ("graph.save", "graph.layout", "graph.export", "node.move",
                       "ui.open", "ui.focus", "ui.select", "ui.expand", "ui.collapse",
                       "ui.canvas.select", "validation.open", "validation.refresh"):
            with self.subTest(action=action):
                self.reject("INVALID_ARGUMENT", self.query, action)
        for action, args in (("graph.capture", dict(destination="out.png")),
                             ("graph.comment.list", dict(save=True)),
                             ("script.export", dict(id="3", destination="out.gia")),
                             ("asset.catalog", dict(path="another.gil")),
                             ("graph.list", dict(limit=501))):
            with self.subTest(action=action):
                self.reject("INVALID_ARGUMENT", mcp.invoke, "online_query",
                            dict(self.bind, operation=action, arguments=args))
        self.pipe.assert_not_called()
        self.reader.assert_not_called()

    def test_knowledge_preview_never_publishes(self):
        versions = dict(sourceVersion="1", targetVersion="2")
        with patch.object(reads.content, "update_knowledge", return_value={}) as update:
            self.reject("INVALID_ARGUMENT", mcp.invoke, "knowledge_update", dict(versions, mode="apply"))
            update.assert_not_called()
            result = mcp.invoke("knowledge_update", versions)
            self.assertEqual(result["source"], "knowledge")
            update.assert_called_once_with(dict(versions, mode="preview"))

    def test_live_comment_query_never_opens_or_focuses_a_tab(self):
        self.pipe.side_effect = [self.info, {"items": []}, self.info]
        self.assertEqual(self.query("graph.comment.list")["source"], "live")
        self.assertEqual([c.args[1]["Action"] for c in self.pipe.call_args_list],
                         ["session.check", "graph.comment.read", "session.check"])

    def test_missing_save_does_not_select_another_file_or_publish_path(self):
        missing = dict(self.info, savedLevelAvailable=False)
        self.pipe.side_effect = [missing, missing, missing]
        self.reject("NO_MATCHING_SAVE", self.query, "asset.catalog")
        self.assertNotIn("savedLevelPath", mcp.invoke("online_attach", self.bind)["data"])
        self.reader.assert_not_called()

    def test_session_or_level_change_discards_live_results(self):
        for change in (dict(session="b"*32), dict(levelId="45"), dict(uid="43"),
                       dict(savedLevelPath="other.gil"), dict(savedLevelAvailable=False)):
            with self.subTest(change=change):
                self.pipe.side_effect = [self.info, {"graphs": []}, dict(self.info, **change)]
                self.reject("SESSION_MISMATCH", self.query, "graph.list")

    def test_revision_rechecked_after_saved_query(self):
        rev = "1"*64
        self.pipe.side_effect = [self.info]
        self.reader.side_effect = [dict(revision=rev, data={}), dict(revision="2"*64)]
        self.reject("REVISION_CONFLICT", self.query, "asset.catalog")
        check, path = self.reader.call_args.args
        self.assertEqual((check["action"], check["expectedRevision"], path),
                         ("info", rev, self.info["savedLevelPath"]))

    def test_script_package_is_memory_only_and_session_scoped(self):
        self.pipe.side_effect = [self.info, self.info]
        body = b"mock script package"
        self.reader.side_effect = [
            dict(revision="1"*64, data={"scriptPackageBase64": reads.encode(body)}),
            dict(revision="1"*64)]
        blob = mcp.invoke("online_script_export", dict(self.bind, id="7"))["data"]["blob"]
        self.assertEqual(self.reader.call_args_list[0].args[0]["action"], "script.package")
        self.assertEqual(self.cache.get(self.scope, blob["uri"]), body)
        for scope in ((124, self.bind["session"]), (123, "b"*32)):
            self.reject("NOT_FOUND", self.cache.get, scope, blob["uri"])
        self.pipe.side_effect = [self.info, dict(self.info, levelId="45")]
        with self.assertRaises(ValueError):
            mcp.read_uri(blob["resourceUri"])

    def test_blob_chunk_limit_and_reassembly(self):
        limit = 4 * 1024**2
        blob = self.cache.put(self.scope, b"x"*limit + b"end")
        args = dict(self.bind, resource=blob["uri"], offset=0, length=limit+1)
        self.reject("INVALID_ARGUMENT", mcp.invoke, "online_blob_read", args)
        self.pipe.assert_not_called()
        self.pipe.side_effect = [self.info, self.info, self.info]
        with self.assertRaises(ValueError):
            mcp.read_uri(blob["resourceUri"])
        part = mcp.invoke("online_blob_read", dict(args, offset=limit, length=16))["data"]
        self.assertTrue(part["complete"])
        self.assertEqual(reads.decoded(part["base64"]), b"end")
        self.assertEqual(part["nextOffset"], blob["size"])

    def test_cache_deduplicates_and_retires_old_entries(self):
        first = self.cache.put(self.scope, b"first")
        self.cache.put(self.scope, b"first")
        self.assertEqual(self.cache.size, 5)
        for i in range(1024):
            self.cache.put(self.scope, i.to_bytes(2, "big"))
        self.reject("NOT_FOUND", self.cache.get, self.scope, first["uri"])
        self.assertEqual(self.cache.size, 2048)

    def test_archive_page_materializes_only_requested_files_and_checks_limit(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp) / "Beyond_Debug_Log"
            directory.mkdir()
            for name, raw in (("a", b"one"), ("b", b"two")):
                (directory / (name+".gia")).write_bytes(bytes(4) + len(raw).to_bytes(4, "big") + raw)
            info = dict(revision="1"*64, data=dict(accountDirectory=tmp))
            store = Mock(return_value={})

            def page(size, cursor=""):
                args = dict(session=self.bind["session"], pageSize=size, cursor=cursor)
                return reads.archive_records(args, "editor_logs", info, None, store, byte_limit=4)["data"]

            first = page(1)
            store.assert_called_once_with(b"one")
            store.reset_mock()
            page(1, first["nextCursor"])
            store.assert_called_once_with(b"two")
            self.reject("PAYLOAD_TOO_LARGE", page, 2)
            (directory / "b.gia").write_bytes(bytes(4) + (3).to_bytes(4, "big") + b"new")
            self.reject("STALE_CURSOR", page, 1, first["nextCursor"])


if __name__ == "__main__":
    unittest.main()
