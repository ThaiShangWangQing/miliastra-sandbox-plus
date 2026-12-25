"""Current-user control pipe and the read model of the editor's native snapshot."""
import base64
import ctypes
import hashlib
import io
import msvcrt
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
import time
from urllib.parse import quote

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent
HOST = PROJECT / "原生路径还原-CSharp"
SYSTEM32 = Path(os.environ["SYSTEMROOT"]) / "System32"
POWERSHELL = str(SYSTEM32 / "WindowsPowerShell/v1.0/powershell.exe")
PREFIX = "BeyondOfflineMcp-"
sys.path.insert(0, str(PROJECT))
from archive import fields, values, only, varint

def encode(data):
    return base64.b64encode(data).decode("ascii")

def decoded(text):
    return base64.b64decode(text, validate=True)

def digest(data):
    return hashlib.sha256(data).hexdigest()

def num(record, field):
    return next(iter(values(record, field)), 0)

def readable(data):
    return data.decode("utf-8", errors="replace")

class Failure(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code

def ok(data, **context):
    return {"status": "ok", "data": data, **context}

def pipe_call(instance, action, **arguments):
    if not re.fullmatch(r"[0-9a-f]{32}", instance):
        raise Failure("UNKNOWN_SESSION", "无效会话标识")
    return request_pipe(PREFIX+instance,dict(action=action, **arguments))

def request_pipe(instance, payload):
    if not re.fullmatch(r"BeyondOfflineMcp-[0-9a-f]{32}|MiliastraOnline-[0-9]{1,10}",instance):
        raise Failure("UNKNOWN_SESSION","无效的编辑器管道")
    path = "\\\\.\\pipe\\" + instance
    request = json.dumps(payload, sort_keys=True, ensure_ascii=False, allow_nan=False).encode("utf8")
    if len(request)>67108864:raise Failure("REQUEST_TOO_LARGE","请求超过 64 MiB")
    started = time.monotonic()
    kernel=ctypes.WinDLL("kernel32",use_last_error=True)
    create=kernel.CreateFileW
    create.argtypes=[ctypes.c_wchar_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_void_p,ctypes.c_uint32,ctypes.c_uint32,ctypes.c_void_p]
    create.restype=ctypes.c_void_p
    while True:
        handle=create(path,0xc0000000,0,None,3,0,None)
        if handle!=ctypes.c_void_p(-1).value:
            f=os.fdopen(msvcrt.open_osfhandle(handle,os.O_RDWR|os.O_BINARY),"r+b",buffering=0)
            break
        error=ctypes.get_last_error()
        if error==231 and time.monotonic()-started<30:
            kernel.WaitNamedPipeW(path,300)
            continue
        # A busy online WPF may take a few seconds to reopen its one-client pipe.
        # Only retry opening the pipe, never replay a submitted editor action.
        if error==2 and time.monotonic()-started<(4 if instance.startswith("MiliastraOnline-") else 1):
            time.sleep(.01)
            continue
        raise Failure("SESSION_UNAVAILABLE", f"控制管道不可用：{instance} (Win32 {error})")
    with f, io.BufferedReader(f) as reader:
        buf = memoryview(struct.pack("<I", len(request)) + request)
        while buf:
            n = f.write(buf)
            if not n:
                raise Failure("CONNECTION_LOST", "请求发送中断")
            buf = buf[n:]
        head = reader.read(4)
        if len(head) != 4:
            raise Failure("CONNECTION_LOST", "宿主未返回完整响应，请使用原请求标识核对")
        size, = struct.unpack("<I", head)
        raw = reader.read(size)
        if len(raw) != size:
            raise Failure("CONNECTION_LOST", "响应中断，请使用原请求标识核对")
    return json.loads(raw)

def checked(result):
    if result["status"] == "error":
        raise Failure(result["error"]["code"], result["error"]["message"])
    return result

def sessions():
    result = []
    for name in os.listdir("//./pipe/"):
        if not name.startswith(PREFIX):
            continue
        try:
            response = checked(pipe_call(name[len(PREFIX):], "info"))
            result.append(dict(**response["data"], revision=response["revision"]))
        except Failure:
            continue
    groups = {}
    for row in result:
        groups.setdefault(os.path.normcase(os.path.realpath(row["levelPath"])), []).append(row)
    for group in groups.values():
        for row in group:
            row["sameLevelHosts"] = len(group)
            row["hostMode"] = ("recovery" if row.get("recoveryError") else
                               "wpf" if row.get("wpfRegistered") and row.get("connections") else
                               "connected" if row.get("connections") else "headless")
            if len(group)>1:
                row["otherInstances"] = [s["instance"] for s in group if s is not row]
                row["warning"] = "同一关卡有多个宿主。请按 instance 附着，只在一个宿主写入。修订冲突后重新读取。"
    return result

def _launch_diagnostic(raw):
    # The package check writes UTF-8. Windows PowerShell 5.1 can still emit a
    # loader error in the OEM code page before any script has a chance to run.
    try:
        return raw.decode("utf-8-sig").strip()
    except UnicodeDecodeError:
        return raw.decode("oem", errors="replace").strip()

def _strict_process_policy():
    return os.environ.get("PSExecutionPolicyPreference", "").casefold() in {"allsigned", "restricted"}

def _powershell_environment():
    env = dict(os.environ)
    # PowerShell 7's Security and Management modules can break WinPS 5.1
    # autoloading. Only change the child environment, never the caller or registry.
    env["PSMODULEPATH"] = str(Path(POWERSHELL).parent / "Modules")
    # Some stdio clients pass a minimal environment. The WPF font cache uses %windir%.
    env.setdefault("WINDIR", env["SYSTEMROOT"])
    return env

def _check_wpf_scripts(environment, strict_caller):
    # WMI starts a separate launcher which may not inherit the agent's policy.
    policy_hint = "PowerShell 执行策略限制了当前脚本。请按设备策略使用获准的签名版本，或联系管理员。"
    if strict_caller or _strict_process_policy():
        raise Failure("LAUNCH_FAILED", policy_hint)
    root = PROJECT.parent
    if str(root).startswith("\\\\"):
        raise Failure("LAUNCH_FAILED", "请将完整项目解压到本机磁盘后再启动编辑器。")
    if not (root / "check-scripts.cmd").is_file():
        raise Failure("LAUNCH_FAILED", "缺少 check-scripts.cmd，请重新完整解压发行包。")
    # Do not pass the project path, level path or any client arguments through cmd.
    # --check never prompts or removes download marks. Keep stdout clean for stdio MCP.
    try:
        result = subprocess.run(
            [str(SYSTEM32 / "cmd.exe"), "/d", "/v:off", "/c", r".\check-scripts.cmd", "--check"],
            cwd=root, env=environment, stdin=subprocess.DEVNULL, capture_output=True,
            creationflags=subprocess.CREATE_NO_WINDOW, timeout=60)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise Failure("LAUNCH_FAILED", f"无法完成脚本预检。{exc}") from exc
    if result.returncode:
        detail = _launch_diagnostic(result.stderr or result.stdout)
        hint = {3: "请先核对下载来源及校验值，双击项目根目录的“首次部署.cmd”完成确认后重试。",
                4: policy_hint}.get(result.returncode, f"脚本预检失败（退出码 {result.returncode}）。")
        raise Failure("LAUNCH_FAILED", (hint + "\n" + detail).strip())

def launch(args):
    # Agent clients commonly own a kill-on-close job. Start the dedicated local
    # launcher through Windows process management so the editor outlives that job.
    # The executable and helper are fixed; the level path stays in a data file.
    with tempfile.TemporaryDirectory(prefix="beyond-editor-launch-") as directory:
        task=Path(directory)
        request = dict(args, traceTransport=os.environ.get("BEYOND_EDITOR_TRACE")=="1",
                       strictCallerPolicy=_strict_process_policy())
        (task/"request.json").write_text(json.dumps(request,ensure_ascii=False),"utf8")
        cmd=subprocess.list2cmdline([sys.executable,"-X","utf8",str(HERE/"editor_launcher.py"),str(task)])
        environment=dict(_powershell_environment(),BEYOND_MCP_LAUNCH_COMMAND=cmd,BEYOND_MCP_LAUNCH_DIRECTORY=str(HERE))
        script=("$ErrorActionPreference='Stop';"
                "$startup=New-CimInstance Win32_ProcessStartup -ClientOnly -Property @{ShowWindow=[uint16]0};"
                "$r=Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments "
                "@{CommandLine=$env:BEYOND_MCP_LAUNCH_COMMAND;CurrentDirectory=$env:BEYOND_MCP_LAUNCH_DIRECTORY;ProcessStartupInformation=$startup};"
                "exit ([int]$r.ReturnValue)")
        run=subprocess.run([POWERSHELL,"-NoProfile","-NonInteractive","-Command",script],env=environment,
                           stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,
                           creationflags=subprocess.CREATE_NO_WINDOW)
        if run.returncode:raise Failure("LAUNCH_FAILED",f"Windows 本地启动器错误 {run.returncode}: "+_launch_diagnostic(run.stderr))
        end=time.monotonic()+120
        while not (task/"result.json").is_file() and time.monotonic()<end:time.sleep(.1)
        if not (task/"result.json").is_file():raise Failure("LAUNCH_FAILED","等待本地启动器超时")
        result=json.loads((task/"result.json").read_text("utf8"))
        if "error" in result:raise Failure(result.get("code","LAUNCH_FAILED"),result["error"])
        return result["session"]

def launch_owned(args):
    path = Path(args["levelPath"]).resolve(strict=True)
    if path.suffix.lower() != ".gil":
        raise ValueError("levelPath 必须是 GIL")
    def matches():
        return [s for s in sessions() if Path(s["levelPath"]).resolve() == path]
    existing = matches()
    if len(existing) > 1:
        raise Failure("AMBIGUOUS_SESSION", "该关卡有多个宿主，请通过 editor_sessions 选择 instance 并用 editor_attach 附着")
    if existing and (not args.get("openWpf", True) or existing[0]["connections"]):
        row=existing[0]
        row["reused"]=True
        row["warning"]="已复用现有宿主，共用同一份存档。写入前请核对最新修订，editor_close 会关闭共享会话。"
        return row
    if args.get("openWpf", True):
        if existing and existing[0].get("recoveryError"):
            raise Failure("RECOVERY_REQUIRED", existing[0]["recoveryError"])
        environment=_powershell_environment()
        _check_wpf_scripts(environment, args.get("strictCallerPolicy", False))
        cmd = [POWERSHELL, "-NoProfile", "-NonInteractive", "-ExecutionPolicy","RemoteSigned","-File", str(HOST/"启动离线编辑器.ps1"), "-LevelFile", str(path)]
        if args.get("uid"):
            cmd += ["-Uid", args["uid"]]
        if args.get("traceTransport"):
            cmd += ["-TraceSession"]
        if existing:
            cmd += ["-Port", str(existing[0]["port"])]
        with tempfile.TemporaryFile() as output:
            p = subprocess.run(cmd,stdin=subprocess.DEVNULL,stdout=output,stderr=subprocess.STDOUT,env=environment,
                               creationflags=subprocess.CREATE_NO_WINDOW)
            output.seek(0)
            diagnostic=_launch_diagnostic(output.read())
        if p.returncode:
            raise Failure("LAUNCH_FAILED", diagnostic.strip())
    else:
        exe = HOST/"bin/r3.24/NativeSession.exe"
        runtime=PROJECT.parent/"运行环境/dotnet"
        environment=dict(os.environ)
        if runtime.is_dir(): environment.update(DOTNET_ROOT=str(runtime), DOTNET_ROOT_X64=str(runtime),BEYOND_MCP_DATA=str(PROJECT.parent/"数据"),
                                               BEYOND_SESSION_LOGS=str(PROJECT.parent/"运行日志"),BEYOND_EDITOR_TRACE="1")
        proc = subprocess.Popen([exe, path, "0"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,env=environment,
                                stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
    for _ in range(120):
        match = matches()
        if len(match) == 1:
            row=match[0]
            row["reused"]=bool(existing)
            if existing:
                row["warning"]="已在已有宿主上连接 WPF，写入前请重新核对当前修订。"
            return row
        if len(match)>1:
            raise Failure("AMBIGUOUS_SESSION","启动期间出现多个宿主，请用 editor_sessions 核对实例，避免并行写入")
        if not args.get("openWpf", True) and proc.poll() is not None:
            break
        time.sleep(.1)
    raise Failure("LAUNCH_FAILED", "未发现新建宿主的控制管道")

def key(record):
    return tuple(str(num(record, f)) for f in (1,2,3,4))

def keydict(k):
    return dict(zip(("domain","kind","subtype","id"), k))

def graph_name(row):
    return readable(next(iter(values(only(row,1),2)), b""))

def wire_fields(raw):
    return [{"field":f, "wire":w, **({"uint":str(v)} if w==0 else {"base64":encode(v)})}
            for f,w,v in fields(raw)]

class Snapshot:
    def __init__(self, result):
        self.revision = result["revision"]
        self.session = result["session"]
        self.documents = {}
        self.graphs = {}
        self.folders = []
        self.names = {}
        self.edges = set()
        self.context = b""
        for packet in result["data"]["packets"]:
            cmd = packet["command"]
            raw = decoded(packet["body"])
            if cmd==1022:self.context=raw
            if cmd == 1010:
                cat = only(raw,1)
                for slot in (2,3):
                    for tree in values(cat, slot):
                        self._folder(str(num(cat,1)), tree, None)
            if cmd != 1017:
                continue
            for group in values(raw,1):
                for doc in values(group,3):
                    k = key(only(doc,1))
                    self.documents[k] = doc
                    for graph in values(doc,20):
                        row = only(graph,1)
                        hdr = only(only(row,1),1)
                        self.graphs[str(num(hdr,2)),str(num(hdr,5))] = (k,row)
                        self.names[k] = graph_name(row)
                    for script in values(doc,30):
                        self.names[k] = readable(next(iter(values(only(script,1),2)),b""))
                    if k[1:3] == ("1","36"):
                        for notice in values(doc,31):
                            item = only(notice,1)
                            body = next(iter(values(item,2)),b"")
                            self.names[k] = readable(next(iter(values(body,501)),b""))
                            descriptor = next(iter(values(body,3)),b"")
                            if num(descriptor,2):
                                self.edges.add((k,("0","1","15",str(num(descriptor,2))),"notification.structure"))
                    for dep in values(doc,2):
                        self.edges.add((k,key(dep),"document.f2"))
        # Treat graph node definitions and typed pins as references. Integers in
        # user constants can have the same value as an unrelated resource ID.
        for k,row in self.graphs.values():
            for node in values(only(row,1),3):
                node_id = num(node,1)
                for slot in (2,3):
                    for hdr in values(node,slot):
                        if num(hdr,3)==22001:
                            self.edges.add((k,("0","23","0",str(num(hdr,5))),f"node[{node_id}].f{slot}"))
                for pin in values(node,4):
                    target = {2:("0","1","2"),18:("0","1","3")}.get(num(pin,4))
                    if target:
                        for v in values(pin,3):
                            for ref in values(v,101):
                                if num(ref,1):
                                    self.edges.add((k,(*target,str(num(ref,1))),f"node[{node_id}].pin.f3.f101.f1"))
        graph_targets={}
        for (_,id_), (target,_) in self.graphs.items():
            graph_targets.setdefault(id_,set()).add(target)
        for k,doc in self.documents.items():
            for field in (11,12):
                for payload in values(doc,field):
                    for metadata in values(payload,3):
                        title=next(iter(values(metadata,2)),b"")
                        if title:self.names[k]=readable(title)
                    for raw in values(payload,1):
                        if field==12:
                            for ref in values(raw,2):
                                self.edges.add((k,("0","1","1",str(num(ref,1))),"instance.prefab"))
                        for component in values(raw,7 if field==11 else 6):
                            if num(component,1)!=3:continue
                            for links in values(component,13):
                                for slot in values(links,1):
                                    for ref in values(slot,1):
                                        family=str(num(ref,501));gid=str(num(ref,2))
                                        target=self.graphs.get((family,gid))
                                        if target:self.edges.add((k,target[0],"mount.graph"))
                    if field==12:
                        for runtime in values(payload,2):
                            for component in values(runtime,12):
                                for links in values(component,13):
                                    for slot in values(links,1):
                                        for ref in values(slot,1):
                                            targets=graph_targets.get(str(num(ref,2)),set())
                                            if len(targets)==1:self.edges.add((k,next(iter(targets)),"instance.mount.graph"))
            for payload in values(doc,17):
                for widget in values(payload,1):
                    parent=num(widget,504)
                    if parent:self.edges.add((k,("0","1","8",str(parent)),"widget.parent"))
                    for packed in values(widget,503):
                        pos=0
                        while pos<len(packed):
                            child,pos=varint(packed,pos)
                            self.edges.add((k,("0","1","8",str(child)),"widget.child"))
            for payload in values(doc,21):
                for row in values(payload,1):
                    node=only(row,1)
                    for hdr in values(node,4):
                        for impl in values(hdr,4):
                            target=self.graphs.get((str(num(impl,2)),str(num(impl,5))))
                            if target:self.edges.add((k,target[0],"definition.implementation"))
                    for meta in values(node,107):
                        for slot in (104,105,106):
                            for ref in values(meta,slot):
                                self.edges.add((k,("0","1","15",str(num(ref,1))),"definition.struct"))
            for field,name_path in ((15,(1,501)),(19,(1,2,1)),(21,(1,1,200)),(25,(1,501)),(27,(1,2))):
                for payload in values(doc,field):
                    items=[payload]
                    for part in name_path:items=[v for item in items for v in values(item,part) if isinstance(v,bytes)]
                    if items:self.names[k]=readable(items[0])
            for wrapper in values(doc,14):
                for row in values(wrapper,1):
                    for component in values(row,4):
                        if num(component,1)==1:
                            for base in values(component,11):
                                self.names[k]=readable(next(iter(values(base,1)),b""))
            for payload in values(doc,24):
                for signal in values(only(payload,1),3):
                    for slot in (1,2,7,9):
                        for hdr in values(signal,slot):
                            self.edges.add((k,("0","23","0",str(num(hdr,5))),f"signal.{readable(only(signal,3))}.f{slot}"))

    def _folder(self,category,tree,parent):
        id_ = str(num(tree,3))
        self.folders.append({"category":category,"id":id_,"parentId":parent,"name":readable(next(iter(values(tree,1)),b"")),
                             "entries":[{"page":str(num(l,1)),"id":str(num(l,2))} for l in values(tree,5)]})
        for child in values(tree,4):
            self._folder(category,child,id_)

    def graph(self, family, id_):
        try:
            return self.graphs[family,id_]
        except KeyError as e:
            families=sorted(f for f,i in self.graphs if i==id_)
            hint=("同 ID 的可用图族为 "+", ".join(families)) if families else "请检查 graph.diagnostics 中的目录引用"
            raise Failure("NOT_FOUND",f"未找到节点图 {family}/{id_}。{hint}") from e

    def uri(self,k):
        dom,kind,sub,id_ = k
        return f"editor://sessions/{self.session}/resources/{kind}/{sub}/{id_}?domain={dom}&rev={self.revision}"

def node_info(n):
    def position(f):
        v=next(iter(values(n,f)),None)
        if v is None:return 0.0
        return struct.unpack("<f",v)[0]
    def instruction(h):
        return {str(i):str(v) for i,w,v in fields(h) if w==0}
    return {"id":str(num(n,1)), "position":{"x":position(5),"y":position(6)},
            "definition":[instruction(h) for h in values(n,2)],
            "pins":[{"keyBase64":encode(only(p,1)), "fields":wire_fields(p),
                     "links":[{"nodeId":str(num(l,1)),"linkBase64":encode(l)} for l in values(p,5)]}
                    for p in values(n,4)], "recordBase64":encode(n)}
