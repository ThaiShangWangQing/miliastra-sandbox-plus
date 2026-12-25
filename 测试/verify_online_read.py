"""Windows integration test for online MCP. The game is never started.

Run with the complete bundle, a numeric .gil sample and a non-empty ordinary graph:
  python -B 测试/verify_online_read.py --bundle <bundle> --level <sample.gil> --graph 1073741895
Repeat with --without-local to exercise a missing/mismatched local save.
Use a sample containing a client script to cover script.read and in-memory GIA export.
The private copy is named after the embedded level ID, even for a renamed sample.
Keep the game and other BeyondEditor windows closed during this test.
"""
import argparse
import asyncio
from base64 import b64decode
from contextlib import contextmanager
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time


# Use the production router and online launcher against a private WPF copy.
# NativeSession chooses a free loopback port. Expose it only until the handshake.
# The real WPF worker is a child of the short-lived editor bootstrap process.
LAUNCH = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = $env:TEST_BUNDLE
$tmp = $env:TEST_DIR
. (Join-Path $root 'TCP平台\在线会话.ps1')
$canvas = Join-Path $root 'TCP平台\WpfCanvas\bin\r1.16.0'
$hostExe = Join-Path $root 'TCP平台\原生路径还原-CSharp\bin\r3.25\NativeSession.exe'
$editor = Join-Path $tmp '编辑器\BeyondEditor.exe'
$profile = Get-Content -LiteralPath (Join-Path $canvas 'editor-profile.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT = Join-Path $root '运行环境\dotnet'
$env:BEYOND_EDITOR_TRACE = '1'
$env:BEYOND_SESSION_LOGS = $tmp
$psi = New-BeyondOnlineStart -Root $tmp -GameExe $hostExe -Editor $editor -CanvasDir $canvas -Runtime (Join-Path $env:DOTNET_ROOT 'dotnet.exe') -Python (Join-Path $root '运行环境\Python\python.exe') -Validator ([IO.Path]::ChangeExtension($hostExe,'.dll')) -Fingerprint $profile.editorDllMd5
$psi.EnvironmentVariables['BEYOND_PLUS_LOCALLOW'] = $env:TEST_LOCAL
$psi.EnvironmentVariables['BEYOND_OFFLINE_ROOT'] = $root
$psi.FileName = $editor
$psi.WorkingDirectory = Split-Path -Parent $editor
if (Get-Process -Name BeyondEditor -ErrorAction SilentlyContinue) { throw 'Close the other WPF editor before testing.' }
$native = Start-Process -FilePath $hostExe -ArgumentList ('"'+$env:TEST_GIL+'" 0') -PassThru -WindowStyle Hidden -RedirectStandardOutput "$tmp\host.out" -RedirectStandardError "$tmp\host.err"
try {
    $deadline = (Get-Date).AddSeconds(25)
    do {
        Start-Sleep -Milliseconds 150
        if ($native.HasExited -or (Get-Date) -gt $deadline) { throw 'Fixture failed to start.' }
        $port = [int](Get-Content -LiteralPath "$tmp\host.out" -TotalCount 1)
    } until ($port)
    $psi.Arguments = "-autoConnect -sourceapp genshin -sourcepid $($native.Id) -language 2 -uid 123456 -serverName cn_gf01"
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\miHoYo\BeyondAssistEditor')
    $name = 'port_h2088097884'
    $old = $key.GetValue($name)
    if ($null -ne $old) { $kind = $key.GetValueKind($name) }
    try {
        $key.SetValue($name,$port,[Microsoft.Win32.RegistryValueKind]::DWord)
        if ((Get-BeyondPublishedPort -Owner $native.Id) -ne $port) { throw 'Wrong TCP owner.' }
        [Diagnostics.Process]::Start($psi).Dispose()
        $deadline = (Get-Date).AddSeconds(85)
        do {
            Start-Sleep -Milliseconds 200
            if ($native.HasExited -or (Get-Date) -gt $deadline) { throw 'WPF handshake timed out.' }
        } until (Select-String -LiteralPath "$tmp\host.err" -SimpleMatch ' recv 1001 ' -Quiet)
    } finally {
        try {
            if ($key.GetValue($name) -eq $port) {
                if ($null -eq $old) { $key.DeleteValue($name) }
                else { $key.SetValue($name,$old,$kind) }
            }
            if ($key.GetValue($name) -ne $old) { throw 'Port changed externally. Preserving the new value.' }
        } finally { $key.Dispose() }
    }
    $workers = @(Get-NetTCPConnection -RemoteAddress 127.0.0.1 -RemotePort $port -State Established |
        ForEach-Object { Get-Process -Id $_.OwningProcess } | Where-Object { $_.Path -eq $editor })
    if ($workers.Count -ne 1 -or $native.HasExited) { throw 'Expected a single connected private WPF worker.' }
    [IO.File]::WriteAllText("$tmp\worker", [string]$workers[0].Id)
    $null = [Console]::ReadLine()
} finally {
    if (!$native.HasExited) { $native.Kill(); $null = $native.WaitForExit(5000) }
    foreach ($p in (Get-Process -Name BeyondEditor -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $editor })) {
        if (!$p.WaitForExit(5000)) { $p.Kill(); $null = $p.WaitForExit(5000) }
    }
}
exit 0
"""


@contextmanager
def fixture(options, tmp, gil):
    shutil.copytree(options.bundle / "编辑器", tmp / "编辑器", ignore=shutil.ignore_patterns("Log"))
    local = tmp / "missing" if options.without_local else tmp
    ps = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0"
    env = dict(os.environ, TEST_BUNDLE=str(options.bundle), TEST_DIR=str(tmp), TEST_GIL=str(gil),
               TEST_LOCAL=str(local), PSModulePath=str(ps / "Modules"))
    command = [str(ps / "powershell.exe"), "-NoProfile", "-NonInteractive", "-Command", LAUNCH]
    with (tmp / "launch.log").open("wb") as log, subprocess.Popen(
            command, env=env, cwd=tmp, stdin=subprocess.PIPE, stdout=log,
            stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW) as process:
        try:
            deadline = time.monotonic() + 125
            while process.poll() is None and time.monotonic() < deadline:
                ready = tmp / "worker"
                if ready.is_file() and ready.stat().st_size:
                    yield int(ready.read_text("ascii"))
                    return
                time.sleep(.2)
            raise RuntimeError("WPF fixture did not start")
        except Exception:
            for file in (tmp / "launch.log", tmp / "host.err", *tmp.rglob("*.editor.log")):
                if file.is_file():
                    with file.open("rb") as stream:
                        stream.seek(max(0, file.stat().st_size - 1300))
                        print(file.name, stream.read().decode("utf8", "replace"), file=sys.stderr)
            raise
        finally:
            process.stdin.close()
            status = process.wait()
            if status:
                for name in ("launch.log", "host.err"):
                    file = tmp / name
                    if file.exists():
                        print(file.read_text("utf8", errors="replace")[-2000:], file=sys.stderr)
                raise RuntimeError(f"WPF fixture failed ({status})")


def fingerprint(file):
    return sha256(file.read_bytes()).hexdigest(), file.stat().st_mtime_ns


def account_files(tmp):
    return {path.relative_to(tmp): fingerprint(path) if path.is_file() else path.stat().st_mtime_ns
            for folder in (tmp / "123456", tmp / "Beyond_Local_Export") if folder.exists()
            for path in (folder, *folder.rglob("*"))}


def sample_info(path):
    from archive import only, values

    raw = path.read_bytes()
    assert int.from_bytes(raw[16:20], "big") == len(raw) - 24, "Unsupported GIL container"
    root = raw[20:-4]
    level = next(iter(values(root, 1)), 0) or int(path.stem)
    assert type(level) is int and 0 < level <= 0xffffffff
    signals = [only(entry, 3).decode("utf8") for section in values(root, 10)
               for group in values(section, 5) for entry in values(group, 3)]
    scripts = {str(only(entry, 1)): entry for section in values(root, 50) for entry in values(section, 1)}
    return str(level), signals, scripts


def verify_session_guard():
    """Simulate a switch between the two identity checks without touching a running editor."""
    from online_read import Failure, Query

    info = dict(pid=123, session="a" * 32, online=True, uid="123456", levelId="7",
                savedLevelAvailable=True, savedLevelPath="7.gil")
    for field, value in (("session", "b" * 32), ("uid", "654321"), ("levelId", "8"),
                         ("savedLevelAvailable", False), ("savedLevelPath", "8.gil")):
        current = info.copy()

        def call(pid, operation, session, arguments):
            if operation == "session.check":
                return current.copy()
            assert operation == "graph.list"
            current[field] = value
            return {"graphs": []}

        try:
            Query(call, info["pid"], info["session"]).query("graph.list", {})
        except Failure as exc:
            assert exc.code == "SESSION_MISMATCH", (field, exc)
        else:
            raise AssertionError(f"Returned stale results after {field} changed")


async def query(client, pid, options, tmp, gil, original):
    from archive import only, values

    async def call(tool, *, rejected=False, **args):
        result = await client.call_tool(tool, args)
        response = result.structured_content
        if bool(result.is_error) != bool(rejected):
            raise AssertionError((tool, args.get("operation"), str(response or result.content)[:600]))
        if rejected:
            if isinstance(rejected, str):
                assert response and response.get("code") == rejected, (args.get("operation"), rejected, response)
            return
        assert response["status"] == "ok", response
        return response

    tools = {t.name: t for t in (await client.list_tools()).tools}
    assert len((await client.list_resource_templates()).resource_templates)==5
    assert len((await client.list_resources()).resources)==2
    assert (await client.read_resource("online://operations/graph.read")).contents[0].text
    assert tools["online_query"].annotations.read_only_hint is True
    assert tools["online_invoke"].annotations.read_only_hint is False
    operations = (await call("online_operations"))["data"]
    allowed = set(operations["readOnlyOperations"])
    writers = {"graph.save", "graph.export", "graph.undo", "node.move", "pin.set", "script.write",
               "backup.create", "backup.restore", "ui.open", "ui.canvas.select", "validation.refresh"}
    assert allowed.isdisjoint(writers) and set(operations["requiresSave"]) <= allowed
    for op in ("graph.get", "pin.list", "folder.tree", "signal.list", "script.export", "validation.run"):
        description = (await call("online_describe", operation=op))["data"]
        assert op in allowed and description["readOnly"]
        assert description["inputSchema"]["additionalProperties"] is False
    for _ in range(120):
        sessions = (await call("online_sessions"))["data"]["sessions"]
        current = next((s for s in sessions if s["pid"] == pid and s["session"]), None)
        if current:
            break
        await asyncio.sleep(.4)
    else:
        raise AssertionError("No active session for the private WPF worker")
    assert current["uid"] == "123456" and current["levelId"] == gil.stem, current
    assert current["savedLevelAvailable"] == (not options.without_local), current
    assert "savedLevelPath" not in current
    target = dict(pid=pid, session=current["session"])
    graph = dict(family=options.family, id=options.graph)
    trace = tmp / "host.err"
    # 1022 exposes the account before the subsequent 1010/1017 resource packets.
    # Wait for the acknowledgement of the host's post-load 1018 callback.
    for _ in range(120):
        if b" recv 1019 " in trace.read_bytes():
            break
        await asyncio.sleep(.25)
    else:
        raise AssertionError("No WPF acknowledgement of the fixture bootstrap")
    trace_start = trace.stat().st_size
    files_before = account_files(tmp)
    checks = []

    async def read(op, source, *, tool="online_query", revision=None, **arguments):
        request = (dict(operation=op, arguments=arguments) if tool in ("online_query", "online_invoke")
                   else arguments)
        if revision:
            request["revision"] = revision
        reply = await call(tool, **target, **request)
        assert reply["source"] == source, (op, reply["source"])
        assert reply["session"] == target["session"], op
        if source == "saved" or "revision" in reply:
            assert reply["revision"].lower() == original[0], op
        assert fingerprint(gil) == original, op
        checks.append(op)
        print(tool, op, source, flush=True)
        return reply["data"]

    async def reject(op, error="INVALID_ARGUMENT", *, revision=None, **arguments):
        request = dict(target, operation=op, arguments=arguments)
        if revision:
            request["revision"] = revision
        await call("online_query", rejected=error, **request)
        assert fingerprint(gil) == original, op

    async def blob(record):
        assert record["uri"] == "online://blobs/" + record["sha256"]
        assert record["resourceUri"].startswith(f"online://sessions/{pid}/{target['session']}/blobs/")
        if record["size"]<=4*1024*1024:
            raw=b64decode((await client.read_resource(record["resourceUri"])).contents[0].blob)
            assert sha256(raw).hexdigest()==record["sha256"]
        data = bytearray()
        while len(data) < record["size"]:
            page = await read("blob.read", "memory", resource=record["uri"], offset=len(data), length=512 * 1024)
            part = b64decode(page["base64"], validate=True)
            assert part and page["size"] == record["size"] and page["sha256"] == record["sha256"]
            data.extend(part)
            assert page["nextOffset"] == len(data) and page["complete"] == (len(data) == record["size"])
        assert len(data) == record["size"] and sha256(data).hexdigest() == record["sha256"]
        return bytes(data)

    info = await read("session.check", "live")
    assert info["levelId"] == gil.stem and info["uid"] == "123456" and "savedLevelPath" not in info

    async def selection():
        data = await read("ui.selection", "live")
        return {v["canvas"]: v["selected"] for v in data["canvases"]}

    before = await selection()
    families = await read("graph.families", "static")
    assert families["total"] == len(families["items"]) and any(
        item["family"] == options.family for item in families["items"])
    page = await read("graph.list", "live", family=graph["family"], keyword=graph["id"])
    assert any(g["id"] == graph["id"] and g["family"] == graph["family"] for g in page["graphs"]), graph
    live = await read("graph.read", "live", **graph)
    assert live["id"] == graph["id"] and live["family"] == graph["family"]
    native = b64decode(live["nativeGraphBase64"], validate=True)
    assert sha256(native).hexdigest() == live["sha256"]

    async def check_graph(source):
        page = await read("graph.get", source, graph=graph, view=source, pageSize=1)
        assert page["source"] == source and len(page["items"]) == 1, "Choose a graph with nodes"
        body = only(await blob(page["record"]), 1)
        assert sha256(body).hexdigest() == page["graphSha256"]
        if source == "live":
            assert body == native and page["model"] == live["source"]
        props = await read("graph.properties.get", source, **graph, view=source)
        assert props["nodeCount"] == page["total"] == len(values(body, 3))
        node = page["items"][0]
        if page["total"] > 1:
            second = await read("graph.get", source, graph=graph, view=source, pageSize=1, cursor=page["nextCursor"])
            assert second["items"][0]["id"] != node["id"]
            await reject("graph.get", "STALE_CURSOR", graph=graph, view=source, nodeIds=[node["id"]],
                         cursor=page["nextCursor"])
        pins = await read("pin.list", source, **graph, view=source, nodeId=node["id"])
        assert pins["source"] == source and pins["total"] == len(node["pins"])
        assert [p["pinKeyBase64"] for p in pins["items"]] == [p["keyBase64"] for p in node["pins"]]
        if source == "live":
            assert pins["definitionSource"] == ("catalog" if options.without_local else "saved+catalog")
        return page

    async def check_folders(source):
        folders = (await read("folder.list", source, view=source))["folders"]
        roots = [f for f in folders if f["parentId"] is None]
        root = max(roots, key=lambda f: len(f["entries"]))
        key = dict(view=source, category=root["category"], id=root["id"])
        folder = await read("folder.get", source, **key)
        assert folder["path"] == (await read("folder.path", source, **key))["path"]
        assert folder["path"][-1]["id"] == root["id"]
        contents = await read("folder.contents", source, **key, pageSize=2)
        assert contents["total"] == len(folder["entries"]) + len(folder["children"])
        search = await read("folder.search", source, **key, query=root["id"], pageSize=2)
        assert search["total"] and all(item["category"] == root["category"] for item in search["items"])

    first = await check_graph("live")
    node_id = first["items"][0]["id"]
    filtered = await read("graph.get", "live", tool="online_graph_get", graph=graph, view="auto", nodeIds=[node_id])
    assert filtered["total"] == 1 and filtered["items"][0]["id"] == node_id
    await check_folders("live")
    assert (await read("folder.tree", "live" if options.without_local else "saved", view="auto"))["roots"]
    assert (await read("ui.window", "live"))["windows"]
    assert (await read("ui.windows", "live"))["windows"]
    await read("session.check", "live", tool="online_invoke")
    for op in sorted(writers):
        await reject(op, True, **graph)
    await reject("graph.read", **graph, save=True)
    await reject("graph.list", limit=501)
    await reject("graph.get", graph=graph, view="invalid")
    await reject("graph.get", graph=graph, view="live", revision=original[0])
    await reject("folder.get", id="1")
    await reject("resource.list", levelPath=str(gil))
    await reject("pin.list", **graph, nodeId=node_id, nativeGraphBase64=live["nativeGraphBase64"])
    await reject("blob.read", "INVALID_RANGE", resource=first["record"]["uri"],
                 offset=first["record"]["size"] + 1, length=1)
    export = tmp / "unexpected.png"
    await reject("graph.capture", **graph, destination=str(export))
    await reject("script.export", id="1", destination=str(export.with_suffix(".gia")))
    assert not export.exists() and not export.with_suffix(".gia").exists()
    for op, args in (("session.check", {}), ("graph.get", {"graph": graph}),
                     ("blob.read", dict(resource=first["record"]["uri"], offset=0, length=1))):
        await call("online_query", rejected="SESSION_MISMATCH", pid=pid, session="0"*32,
                   operation=op, arguments=args)
    if options.without_local:
        for op, args in (("graph.get", dict(graph=graph, view="saved")), ("folder.tree", dict(view="saved")),
                         ("pin.list", dict(graph, view="saved", nodeId=node_id)), ("resource.list", {}),
                         ("signal.list", {}), ("backup.list", {}), ("validation.run", {})):
            await reject(op, "NO_MATCHING_SAVE", **args)
        await reject("graph.get", "NO_MATCHING_SAVE", graph=graph, view="auto", revision=original[0])
    else:
        saved = await check_graph("saved")
        assert saved["key"]["id"] == graph["id"]
        await check_folders("saved")
        await reject("graph.get", "REVISION_CONFLICT", graph=graph, view="auto", revision="0"*64)
        issues = await read("graph.diagnostics", "saved", pageSize=2)
        assert issues["graphs"] > 0 and issues["total"] == sum(issues["counts"].values())
        assert len(issues["items"]) == min(2, issues["total"])
        resources = await read("resource.list", "saved", tool="online_resources", family=graph["family"],
                               query=graph["id"], revision=original[0].upper())
        item = next(item for item in resources["items"] if item["key"] == saved["key"])
        assert item["uri"].startswith("online://")
        via_uri=json.loads((await client.read_resource(item["uri"])).contents[0].text)
        assert via_uri["data"]["key"]==saved["key"] and via_uri["revision"]==original[0]
        resource = await read("resource.get", "saved", tool="online_resource_get", key=item["key"], format="protobuf")
        assert resource["key"] == item["key"] and resource["record"]["size"] == item["size"]
        assert only(only(await blob(resource["record"]), 20), 1) == await blob(saved["record"])
        refs = await read("resource.references", "saved", tool="online_references", key=item["key"], pageSize=5)
        assert refs["indexed"] and len(refs["items"]) == min(5, refs["total"])
        assert all(item["key"] in (r["from"], r["to"]) for r in refs["items"])

        _, expected_names, scripts = sample_info(gil)
        signals = (await read("signal.list", "saved"))["signals"]
        assert sorted(s["name"] for s in signals) == sorted(expected_names)
        if signals:
            signal = next(s for s in signals if s["name"] and expected_names.count(s["name"]) == 1)
            detail = await read("signal.get", "saved", name=signal["name"])
            assert detail["name"] == signal["name"]
            assert [(p["name"], p["type"]) for p in detail["parameters"]] == [
                (p["name"], p["type"]) for p in signal["parameters"]]
            usage = await read("signal.references", "saved", name=signal["name"])
            assert usage["total"] == len(usage["references"]) and usage["roles"] == detail["roles"]
        if scripts:
            script_id, record = next(iter(scripts.items()))
            script = await read("script.read", "saved", id=script_id)
            assert await blob(script["record"]) == record
            assert script["source"] == next(iter(values(record, 5)), b"").decode("utf8")
            export = await read("script.export", "saved", tool="online_script_export", id=script_id)
            package = await blob(export["blob"])
            assert export["format"] == "gia"
            assert struct.unpack(">5I", package[:20]) == (len(package)-4, 1, 806, 3, len(package)-24)
            assert int.from_bytes(package[-4:], "big") == 1657
            assert only(only(only(package[20:-4], 1), 35), 1) == record
        else:
            for op in ("script.read", "script.export"):
                await reject(op, "NOT_FOUND", id="1")

        compounds = (await read("compound.list", "saved"))["compounds"]
        if compounds:
            cid = compounds[0]["id"]
            detail = await read("compound.get", "saved", id=cid)
            callers = await read("compound.references", "saved", id=cid)
            assert detail["id"] == callers["id"] == cid
            assert isinstance(detail["pins"], list) and isinstance(callers["callers"], list)
        else:
            for op in ("compound.get", "compound.references"):
                await reject(op, "NOT_FOUND", id="1")
        for op, field in (("asset.catalog", "files"),
                          ("log.list", "items"), ("report.list", "items")):
            assert isinstance((await read(op, "saved"))[field], list), op
        settings = await read("log.settings.get", "saved")
        watches = await read("debug.watch.get", "saved")
        assert watches["settingsRevision"] == settings["settingsRevision"] and settings["source"] == "default"
        baseline = await read("debug.logs.follow", "saved", cursor="", waitMs=0)
        follow = await read("debug.logs.follow", "saved", cursor=baseline["cursor"], waitMs=0)
        assert baseline["baseline"] and not follow["baseline"] and follow["events"] == []
        backups = await read("backup.list", "saved")
        backup = next(b for b in backups["items"] if b["label"] == "sample.gil")
        assert (await read("backup.get", "saved", id=backup["id"]))["revision"] == original[0]
        report = await read("validation.run", "saved", category="playtest", limit=2)
        assert report["revision"] == original[0] and len(report["results"]) == 2
        last = await read("validation.run", "saved", category="playtest", offset=report["total"]-1, limit=1)
        row, = last["results"]
        assert row["category"] == "playtest" and row["code"] == "6103" and row["status"] == "unavailable"
    assert await selection() == before, "The set of visible canvases or their selection changed"
    await asyncio.sleep(1.3)
    assert account_files(tmp) == files_before, "Read operation changed account files or exports"
    received = re.findall(rb" recv (\d+) ", trace.read_bytes()[trace_start:])
    assert received and set(received) <= {b"0", b"1016", b"1019", b"1025"}, received
    return dict(pid=pid, local=not options.without_local, checks=checks,
                tcpReceived=sorted(set(map(int, received))))


async def main(options):
    from mcp.client import Client
    from mcp.client.stdio import StdioServerParameters
    server = options.bundle / "TCP平台/MCP/online_mcp.py"
    sys.path[:0] = [str(server.parent), str(server.parent.parent)]
    verify_session_guard()
    params = StdioServerParameters(command=sys.executable, args=["-I", "-B", "-X", "utf8", str(server)])
    source = fingerprint(options.level)
    level_id = sample_info(options.level)[0]
    with tempfile.TemporaryDirectory(prefix="online-read-", dir=options.temp_dir) as folder:
        tmp = Path(folder).resolve()
        gil = tmp / "123456/Beyond_Local_Save_Level" / level_id / (level_id + ".gil")
        gil.parent.mkdir(parents=True)
        shutil.copyfile(options.level, gil)
        backup = gil.parent / "TCP平台备份/sample.gil"
        backup.parent.mkdir()
        shutil.copyfile(gil, backup)
        original = fingerprint(gil)
        assert original[0] == source[0]
        try:
            async with Client(params, mode="2026-07-28", read_timeout_seconds=180) as client:
                with fixture(options, tmp, gil) as pid:
                    result = await query(client, pid, options, tmp, gil, original)
        finally:
            assert fingerprint(options.level) == source, "Sample changed"
            assert fingerprint(gil) == original, "Fixture changed"
            assert not gil.with_name(gil.name + ".comments.json").exists(), "Unexpected sidecar"
        result.update(sha256Before=original[0], sha256After=fingerprint(gil)[0], portRestored=True)
        print("PASS", json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bundle", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--level", required=True, type=Path)
    parser.add_argument("--family", default="20000")
    parser.add_argument("--graph", required=True)
    parser.add_argument("--without-local", action="store_true")
    parser.add_argument("--temp-dir", type=Path)
    options = parser.parse_args()
    options.bundle = options.bundle.resolve(strict=True)
    options.level = options.level.resolve(strict=True)
    if not __debug__ or not re.fullmatch(r"[1-9][0-9]*\.gil", options.level.name):
        parser.error("Use a numeric .gil sample with Python assertions enabled.")
    python = options.bundle / "运行环境/Python/python.exe"
    if not python.samefile(sys.executable):
        raise SystemExit(subprocess.call([str(python), "-I", "-B", "-X", "utf8", *sys.argv]))
    asyncio.run(main(options))
