"""Read-only query adapter. No offline session, offline pipe or caller-selected file."""
from collections import OrderedDict
from copy import deepcopy
import json
import os
from pathlib import Path
import re
import subprocess
import threading
from types import SimpleNamespace

from archive import GRAPH_REGISTRY, message, only, values
from editor_host import HERE, HOST, Failure, Snapshot, checked, decoded, digest, encode, node_info, num, readable
import editor_content as content
import editor_debug as debug
from editor_tools import OPS, TOOLS, paged, read_snapshot, archive_records, validate, signal_list
import compound_tools
import signal_tools
import graph_index
import workspace_tools

ID = {"type":"string","pattern":"^(0|[1-9][0-9]*)$"}
BIND = {"pid":{"type":"integer","minimum":1,"maximum":4294967295},
        "session":{"type":"string","pattern":"^[a-f0-9]{32}$"}}
REV = {"type":"string","pattern":"^[a-fA-F0-9]{64}$"}
VIEW = {"enum":["auto","saved","live"]}
LIVE = {"get","ui.canvas.get","ui.window","ui.windows","ui.selection","graph.current","graph.introspect","validation.get",
        "script.list","script.get","debug.watch.live",
        "graph.capture","graph.comment.list","graph.list","graph.read","session.check"}
SAVED = {"asset.catalog","catalog.read","resource.list","resource.get","resource.references",
         "signal.list","signal.get","signal.references","compound.list","compound.get","compound.references",
         "script.read","script.export","backup.list","backup.get","graph.diagnostics","validation.run",
         "log.list","report.list","debug.logs.follow","debug.watch.get","log.settings.get","prefab.preview"}
FLEX = {"graph.get","graph.properties.get","pin.list","folder.list"} | workspace_tools.FOLDERS
EXTRA = {"graph.families","debug.trace.read","blob.read"}
READS = LIVE | SAVED | FLEX | EXTRA
ALIASES = dict(online_resources="resource.list",online_resource_get="resource.get",
               online_references="resource.references",online_graph_get="graph.get",online_logs="log.list",
               online_reports="report.list",online_script_export="script.export",online_blob_read="blob.read",
               online_attach="session.check")
KNOWLEDGE = ("knowledge_sources","knowledge_search","knowledge_read","knowledge_update")
TEXT = {"get":"读取可见画布及选区","session.check":"确认进程、在线账号和关卡仍匹配",
        "script.list":"分页读取在线 WPF 脚本列表、目录和路径。",
        "script.get":"读取当前 WPF 中指定脚本的名称、目录和路径。",
        "debug.watch.live":"查询已打开日志面板的实时监听设置及修订号。",
        "ui.window":"列出 WPF 窗口的标题、显示和活动状态",
        "ui.selection":"读取可见画布的节点选区、焦点和当前节点图目录树的可见行及临时标识。",
        "ui.windows":"读取窗口与画布选区","graph.list":"按图族、名称或 ID 分页读取 WPF 已登记的普通图",
        "graph.read":"读取普通图的实时原生正文，优先可见画布，再查已加载注册表",
        "folder.list":"列出实时目录或指定 view=saved 查询存档目录","asset.catalog":"只读列出本地 GIA 资产",
        "catalog.read":"读取本地快照生成的初始化目录","signal.list":"列出已保存信号及参数",
        "script.read":"读取已保存脚本记录和内联源码","script.export":"在内存中生成脚本 GIA，使用 blob.read 分块读取",
        "blob.read":"读取本次在线会话产生的内存数据块","prefab.preview":"从已保存快照生成预制体预览",
        "log.settings.get":"读取本地日志设置或默认值","debug.watch.get":"读取本地监听设置，不代表游戏实时开关",
        "graph.comment.list":"读取可见画布注释，查询入口不切换页签","graph.capture":"只读取画布原生快照，不导出文件",
        "validation.run":"检查已保存的关卡，不请求试玩、不探测写权限"}
def schema(properties=None, required=()):
    return dict(type="object",properties=properties or {},required=list(required),additionalProperties=False)

def description(op):
    entry=OPS.get(op,{})
    return TEXT.get(op) or entry.get("description") or TOOLS.get(entry.get("tool"),{}).get("description") or op

def arguments(op):
    if op=="script.get":return schema({"id":ID},["id"])
    if op=="script.list":return schema({"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":500}})
    if op=="graph.list":
        return schema(dict(family=ID,keyword={"type":"string"},offset={"type":"integer","minimum":0},
                           limit={"type":"integer","minimum":1,"maximum":500}))
    if op=="graph.read":return schema(dict(family=ID,id=ID),["family","id"])
    if op=="blob.read":
        spec=deepcopy(TOOLS["editor_blob_read"]["inputSchema"])
        spec["properties"]["length"]["maximum"]=4*1024*1024
        return spec
    if op=="script.export":return schema({"id":ID},["id"])
    if op=="folder.list":return schema({"category":ID,"view":VIEW})
    if op not in OPS:return schema()
    spec=deepcopy(OPS[op]["inputSchema"])
    if op in FLEX:spec["properties"]["view"]=VIEW
    if op=="graph.capture":spec["properties"].pop("destination",None)
    if op=="graph.comment.list":
        spec["required"]=[]
        spec["properties"]["canvas"]={"type":"string","minLength":1}
        spec["dependentRequired"]={"family":["id"],"id":["family"]}
    return spec

SCHEMAS={op:arguments(op) for op in sorted(READS)}
def describe(op):
    return dict(operation=op,description=description(op),readOnly=True,inputSchema=SCHEMAS[op],
                source="saved" if op in SAVED else "live" if op in LIVE else "selectable" if op in FLEX
                else "static" if op=="graph.families" else "memory")

# Never accept a path from an MCP request. Pin identity, save path and revision
# for one call, check again before returning even when a snapshot was cached.
def identity(value):
    return tuple(value.get(k) for k in ("pid","session","uid","levelId","savedLevelPath","savedLevelAvailable"))

def public(info):
    return {k:v for k,v in info.items() if k!="savedLevelPath"}

class Payloads:
    def __init__(self):
        self.items=OrderedDict()
        self.size=0
        self.lock=threading.Lock()
    def put(self,session,data):
        key=digest(data)
        with self.lock:
            if len(data)>128*1024**2:raise Failure("PAYLOAD_TOO_LARGE","数据块超出在线内存上限")
            if (session,key) not in self.items:
                self.items[session,key]=data
                self.size+=len(data)
            self.items.move_to_end((session,key))
            while self.size>128*1024**2 or len(self.items)>1024:
                self.size-=len(self.items.popitem(last=False)[1])
        return {"uri":f"online://blobs/{key}","sha256":key,"size":len(data),
                "resourceUri":f"online://sessions/{session[0]}/{session[1]}/blobs/{key}"}
    def get(self,session,uri):
        match=re.fullmatch("online://blobs/([0-9a-f]{64})",uri)
        with self.lock:
            if match and (session,match[1]) in self.items:
                return self.items[session,match[1]]
        raise Failure("NOT_FOUND","该数据块已过期或属于其他会话，请重新查询")

PAYLOADS=Payloads()
class Query:
    def __init__(self, call, pid, session, revision=None):
        self.call=lambda op,args=None:call(pid,op,session,args or {})
        self.info=self.call("session.check")
        if self.info.get("pid")!=pid or self.info.get("session")!=session or not self.info.get("online"):
            raise Failure("SESSION_MISMATCH","在线进程与会话不匹配")
        self.session=session
        self.scope=(pid,session)
        self.expected=revision
        self.revision=None
        self.source="live"
        self.snapshot=None
    def put(self,raw):return PAYLOADS.put(self.scope,raw)
    def fetch(self,uri):return PAYLOADS.get(self.scope,uri)
    def saved(self,action,**kwargs):
        path=self.info.get("savedLevelPath")
        if not path or not self.info.get("savedLevelAvailable"):
            raise Failure("NO_MATCHING_SAVE","当前会话没有严格匹配的本地 GIL，请改查实时图或先在游戏中保存")
        request=dict(action=action,uid=self.info["uid"],levelId=self.info["levelId"],session=self.session,**kwargs)
        expected=self.revision or self.expected
        if expected:request["expectedRevision"]=expected
        result=self.run_reader(request,path)
        if expected and result["revision"]!=expected.lower():
            raise Failure("REVISION_CONFLICT","只读快照与请求版本不一致")
        self.revision=result["revision"]
        self.source="saved"
        return result
    def run_reader(self,request,path=None):
        exe=HOST/"bin/r3.25/NativeSession.exe"
        runtime=HERE.parents[1]/"运行环境/dotnet"
        env=dict(os.environ)
        env.pop("BEYOND_WPF_CONTEXT_73",None)
        if runtime.is_dir():env.update(DOTNET_ROOT_X64=str(runtime),DOTNET_ROOT=str(runtime))
        command=[str(exe),"--online-backup" if request.get("action")=="backup.create" else "--online-read"]
        if path:command.append(path)
        p=subprocess.run(command,input=json.dumps(request,allow_nan=False).encode(),
            capture_output=True,env=env,creationflags=subprocess.CREATE_NO_WINDOW,timeout=90)
        if p.returncode:raise Failure("READER_FAILED",f"本机只读解析器错误 {p.returncode}")
        result=checked(json.loads(p.stdout))
        if result["session"]!=self.session:
            raise Failure("SESSION_MISMATCH","只读解析结果与当前会话不符")
        return result
    def view(self):
        if self.snapshot is None:self.snapshot=Snapshot(self.saved("snapshot"))
        return self.snapshot
    def live_graph(self,graph):
        row=self.call("graph.read",graph)
        body=decoded(row["nativeGraphBase64"])
        hdr=only(body,1)
        if (digest(body)!=row["sha256"] or str(num(hdr,2))!=graph["family"] or
                str(num(hdr,5))!=graph["id"]):
            raise Failure("GRAPH_MISMATCH","原生图号或内容校验不匹配")
        return row,body
    def query(self,op,args):
        if op not in READS:raise Failure("READ_ONLY","只读入口拒绝该操作")
        validate(SCHEMAS[op],args)
        if self.expected and (op not in SAVED|FLEX or args.get("view")=="live"):
            raise Failure("INVALID_ARGUMENT","存档修订仅适用于已保存数据")
        data=self.read(op,dict(args))
        source=self.source
        if self.revision:self.saved("info")
        if identity(self.call("session.check"))!=identity(self.info):
            raise Failure("SESSION_MISMATCH","读取时切换了关卡，已丢弃过期结果")
        return dict(status="ok",source=source,session=self.session,data=data,
                    **({"revision":self.revision} if self.revision else {}))

    def live_folders(self,args):
        rows=self.call("folder.list",{"category":args["category"]} if "category" in args else {})
        folders=rows["folders"]
        families={graph_index.BY_PAGE[e["page"]] for f in folders for e in f["entries"]
                  if e["page"] in graph_index.BY_PAGE}
        names={}
        if families:
            offset=0
            while True:
                page=self.call("graph.list",dict(offset=offset,limit=500))
                for graph in page["graphs"]:
                    names[graph["family"],graph["id"]]=graph["name"]
                if page.get("nextOffset") is None:break
                offset=page["nextOffset"]
        for f in folders:
            f["name"]=f.get("name") or ""
        scope=digest(json.dumps([self.session,folders,sorted(names.items())],sort_keys=True).encode())
        return SimpleNamespace(folders=folders,live_names=names,revision=scope)
    def read(self,op,args):
        if op=="session.check":return public(self.info)
        if op in LIVE:
            if op=="graph.comment.list":op="graph.comment.read"
            return self.call(op,args)
        if op=="graph.families":
            self.source="static"
            return dict(items=graph_index.registry(),total=len(GRAPH_REGISTRY))
        if op in ("debug.trace.read","blob.read"):
            self.source="memory"
            raw=self.fetch(args["resource"])
            if op=="debug.trace.read":return debug.trace_page(raw,args["offset"],args["limit"])
            start=args["offset"]
            if start>len(raw):raise Failure("INVALID_RANGE","起始位置超过数据长度")
            part=raw[start:start+args["length"]]
            end=start+len(part)
            return dict(base64=encode(part),sha256=digest(raw),size=len(raw),nextOffset=end,complete=end==len(raw))
        mode=args.pop("view","auto")
        if mode=="auto":
            mode="saved" if self.expected or (op in workspace_tools.FOLDERS and self.info.get("savedLevelAvailable")) else "live"
        if op=="folder.list" or op in workspace_tools.FOLDERS:
            v=self.live_folders(args) if mode=="live" else self.view()
            if op=="folder.list":
                return dict(folders=[dict(f,entries=[graph_index.describe_entry(v,f,e) for e in f["entries"]])
                                     for f in v.folders if args.get("category",f["category"])==f["category"]])
            return workspace_tools.directory_view(v,op,args,paged)
        if op=="graph.diagnostics":
            return graph_index.diagnostics(self.view(),self.saved("graph.inventory")["data"]["items"],args,paged)
        if op in ("graph.get","graph.properties.get","pin.list") and mode=="live":
            graph=args["graph"] if op=="graph.get" else {k:args[k] for k in ("family","id")}
            row,g=self.live_graph(graph)
            if op=="pin.list":
                params=dict(args,view="live",nativeGraphBase64=row["nativeGraphBase64"])
                if self.info.get("savedLevelAvailable"):
                    result=self.saved(op,**params)["data"]
                    result["definitionSource"]="saved+catalog"
                else:
                    result=self.run_reader(dict(params,session=self.session,action=op))["data"]
                    result["definitionSource"]="catalog"
                self.source="live"
                return result
            if op=="graph.properties.get":
                return compound_tools.properties(g,graph)
            nodes=values(g,3)
            if "nodeIds" in args:
                wanted=set(args["nodeIds"])
                nodes=[n for n in nodes if str(num(n,1)) in wanted]
            page=paged(nodes,args,self.session+row["sha256"])
            page["items"]=[node_info(n) for n in page["items"]]
            return dict(**page,**graph,name=row["name"],graphSha256=row["sha256"],source="live",
                        model=row["source"],record=self.put(message(1,g)),variables=[encode(z) for z in values(g,6)],
                        edges=[encode(z) for z in values(g,4)])
        if op=="pin.list":return self.saved(op,**args,view="saved")["data"]
        if op in ("resource.list","resource.get","resource.references","graph.get"):
            tool=OPS[op]["tool"]
            result=read_snapshot(tool,args,self.view(),self.put)["data"]
            if op=="resource.list":
                for item in result["items"]:
                    item["uri"]=item["uri"].replace("editor://sessions/",f"online://sessions/{self.scope[0]}/",1)
            return result
        if op in compound_tools.READS:return compound_tools.read(self.view(),op,args)
        if op in ("signal.references","signal.get"):return signal_tools.read(self.view(),op,args)
        if op=="signal.list":return signal_list(self.view())
        if op=="script.export":
            body=self.saved("script.package",id=args["id"])["data"]
            return dict(blob=self.put(decoded(body["scriptPackageBase64"])),format="gia")
        if op=="script.read":
            doc=self.view().documents.get(("0","30","0",args["id"]))
            if not doc:raise Failure("NOT_FOUND","未找到脚本")
            record=only(only(doc,30),1)
            return dict(name=readable(only(record,2)),path=readable(next(iter(values(record,3)),b"")),
                        source=readable(next(iter(values(record,5)),b"")),record=self.put(record))
        if op=="catalog.read":return dict(bootstrap=self.put(self.view().context))
        if op=="prefab.preview":return self.saved("prefabPreview",id=args["id"])["data"]
        if op=="asset.catalog":return self.saved("catalog")["data"]
        if op in ("log.settings.get","debug.watch.get"):
            data=self.saved("logSettings")["data"]
            if op=="debug.watch.get": data.update(debug.watch_lists(decoded(data.pop("requestBase64"))))
            return data
        if op in ("log.list","report.list","debug.logs.follow"):
            info=self.saved("info",withLoadLimits=op=="report.list")
            account=Path(info["data"]["accountDirectory"])
            folder=account/("Beyond_Performance_Report" if op=="report.list" else "Beyond_Debug_Log")
            if folder.is_symlink() or (hasattr(folder,"is_junction") and folder.is_junction()):
                raise Failure("UNSAFE_PATH","拒绝重定向的日志目录")
            if op=="debug.logs.follow":
                return debug.follow(account,self.session,args["cursor"],args["waitMs"],store=self.put,fetch=self.fetch)
            wanted=debug.graph_id(self.view(),args["graph"]) if "graph" in args else None
            name="editor_reports" if op=="report.list" else "editor_logs"
            return archive_records(dict(args,session=self.session),name,info,wanted,self.put,byte_limit=128*1024**2)["data"]
        if op in ("backup.list","backup.get","validation.run"):
            data=self.saved(op,**({"id":args["id"]} if op=="backup.get" else {}))["data"]
            if op=="backup.list":
                return paged(data["items"],args,digest(json.dumps(data["items"],sort_keys=True).encode()))
            if op=="validation.run":
                visible=[r for r in data["results"] if r["category"]==args.get("category",r["category"])]
                offset=args.get("offset",0)
                data.update(total=len(visible),results=visible[offset:offset+args.get("limit",len(visible))])
            return data
        raise Failure("UNSUPPORTED_OPERATION",op)
