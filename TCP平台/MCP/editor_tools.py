"""Domain operations exposed by the offline editor adapter."""
from pathlib import Path
from collections import OrderedDict
import atexit
import hashlib
import json
import os
import re
import threading
from urllib.parse import urlsplit, parse_qs

from jsonschema import Draft202012Validator
from editor_host import (HERE, Failure, Snapshot, checked, decoded, digest, encode, fields, keydict,
                         launch, node_info, num, ok, only, pipe_call, readable, sessions, values, wire_fields)
import editor_content as content
import editor_debug as debug
import workspace_tools
import graph_index
import signal_tools
import compound_tools
from archive import GRAPH_REGISTRY, message, number, uint

CONTRACT=json.loads((HERE/"编辑器接口契约.json").read_text("utf-8-sig"))
TOOLS={t["name"]:t for t in CONTRACT["listToolsResult"]["tools"]}
ID={"type":"string","pattern":"^(0|[1-9][0-9]*)$"}
STR={"type":"string"}
INDEX={"type":"integer","minimum":0}
POSITION={"type":"object","properties":{"x":{"type":"number"},"y":{"type":"number"}},"required":["x","y"],"additionalProperties":False}
TYPES={"family":ID,"id":ID,"name":STR,"folderId":ID,"parentId":ID,"category":ID,"page":ID,"nodeId":ID,
       "path":STR,"source":STR,"recordBase64":STR,"position":POSITION,"pinKeyBase64":STR,"valueBase64":STR,
       "linkBase64":STR,"definitionKeyBase64":STR,"index":INDEX,"requestBase64":STR,"definitionsBase64":STR,"kind":ID,"subtype":ID,
       "settingsRevision":STR}
def typed(properties):
    return {"type":"object","properties":properties,"required":list(properties),"additionalProperties":False}
ENDPOINT=typed({"nodeId":ID,"kind":{"enum":[1,2,3,4]},"index":INDEX})
TYPES.update({"from":ENDPOINT,"to":ENDPOINT,"groups":{"type":"array","items":{"type":"array",
              "items":typed({"family":ID,"id":ID,"kind":ID})}}})
OPS={}
def operation(name,keys,binding,write=True):
    names=keys.split()
    OPS[name]={"operation":name,"domain":name.split(".")[0],"write":write,"binding":binding,"available":True,
               "transactional":write and name!="log.settings.set","outputSchema":TOOLS["editor_invoke"]["outputSchema"],
               "inputSchema":{"type":"object","properties":{k:TYPES[k] for k in names},"required":names,"additionalProperties":False}}

for name,args,binding in [
    ("graph.create","family name folderId","beyondInstructionGraphService.create"),
    ("graph.rename","family id name","beyondInstructionGraphService.modifyname"),
    ("graph.delete","family id","beyondInstructionGraphService.delete"),
    ("graph.replace","family id recordBase64","GIL 10.1 / 10.4"),
    ("node.move","family id nodeId position","graph node f5/f6 float32"),
    ("node.add","family id nodeId recordBase64","graph f3"),
    ("node.instantiate","family id nodeId definitionKeyBase64","native instruction key; custom definitions resolve their base in GIL 10.2"),
    ("node.replace","family id nodeId recordBase64","graph f3"),
    ("node.remove","family id nodeId","graph f3 and pin f5 references"),
    ("pin.set","family id nodeId pinKeyBase64 valueBase64","graph node f4/pin f3"),
    ("pin.reset","family id nodeId pinKeyBase64","graph node f4/pin f3"),
    ("edge.connect","family id nodeId pinKeyBase64 linkBase64","graph pin f5"),
    ("edge.disconnect","family id nodeId pinKeyBase64 linkBase64","graph pin f5"),
    ("edge.link","family id from to","flow output → input or data output → input"),
    ("edge.unlink","family id from to","graph pin f5"),
    ("variable.add","family id recordBase64","graph f6"),
    ("variable.replace","family id index recordBase64","graph f6"),
    ("variable.remove","family id index","graph f6"),
    ("folder.create","category parentId name","1013 action 6"),("folder.rename","category id name","1013 action 3"),
    ("folder.move","category id parentId name","1013 action 3"),("folder.delete","category id","1013 action 7"),
    ("resource.move","category page id folderId","1011 action 3"),
    ("script.create","folderId name","beyondClientScriptService.create"),
    ("script.rename","id name","beyondClientScriptService.modifyname"),
    ("script.path","id path","beyondClientScriptService.modifypath"),("script.write","id source","GIL 50 inline Lua"),
    ("script.delete","id","beyondClientScriptService.delete"),("resource.replace","kind subtype id recordBase64","camera/tag/widget property record"),
    ("mount.set","subtype id groups","1024 typed prefab or instance mount"),
    ("mount.apply","requestBase64","1024 mount document"),("signal.apply","requestBase64 definitionsBase64","1024 applied signal + 1014 definitions"),
    ("log.settings.set","settingsRevision requestBase64","3001/3003")]:
    operation(name,args,binding)
for name,args,binding in [("folder.list","","1010"),("asset.catalog","","1020 content hashes"),
                          ("catalog.read","","1022"),("signal.list","","1017 / signal f24"),
                          ("script.read","id","1017 / script f30"),("log.settings.get","","3003"),
                          ("prefab.preview","id","beyondEditObjService.RequestPrefabInstance")]:
    operation(name,args,binding,False)

ALIASES={"graph.get":("editor_graph_get","1017 / f20"),"resource.list":("editor_resources","1017"),
         "resource.get":("editor_resource_get","1017"),"resource.references":("editor_references","typed resource keys"),
         "asset.import":("editor_asset_import","beyondExportService.DoImport"),
         "script.export":("editor_script_export","beyondExportService.DoExportClientScript"),
         "log.list":("editor_logs","3006"),"report.list":("editor_reports","1025 / 1026")}
for op,(tool,binding) in ALIASES.items():
    template=TOOLS[tool];spec=template["inputSchema"]
    props={k:v for k,v in spec["properties"].items() if k not in ("session","expectedRevision","revision","requestId")}
    OPS[op]={"operation":op,"domain":op.split(".")[0],"write":not template["annotations"]["readOnlyHint"],
             "binding":binding,"available":True,"transactional":False,"tool":tool,
             "inputSchema":dict(spec,properties=props,required=[k for k in spec["required"] if k in props]),
             "outputSchema":template["outputSchema"]}
TYPES.update({"graphs":{"type":"array","items":typed({"family":ID,"id":ID})},"element":STR,
              "canvas":STR,"nodeIds":{"type":"array","items":ID,"uniqueItems":True},
              "resource":STR,"offset":INDEX,"limit":{"type":"integer","minimum":1},
              "waitMs":{"type":"integer","minimum":0,"maximum":30000},"cursor":STR})
for name,args,binding,write in [
    ("debug.watch.get","","WPF 3003 graph watch lists",False),
    ("debug.watch.set","settingsRevision graphs","WPF 3001/3003 graph watch lists",True),
    ("debug.trace.read","resource offset limit","3006 row.f21, HT60hd7JEs6M0LXjSLQ0.InPinId/OutPinId",False),
    ("debug.logs.follow","cursor waitMs","COAGAJAJLKG.HPAGINPBENK / Beyond_Debug_Log",False),
    ("ui.window","","registered WPF worker / foreground window",False),
    ("ui.focus","","registered WPF worker / foreground window",True),
    ("ui.selection","","WPF UI Automation SelectionItemPattern",False),
    ("ui.canvas.get","","WPF vmNodes / native selection manager",False),
    ("ui.canvas.select","canvas nodeIds","WPF native canvas node selection",True),
    ("ui.expand","element","WPF UI Automation ExpandCollapsePattern.Expand",True),
    ("ui.collapse","element","WPF UI Automation ExpandCollapsePattern.Collapse",True),
    ("ui.select","element","WPF UI Automation SelectionItemPattern.Select",True)]:
    operation(name,args,binding,write)
    OPS[name]["transactional"]=False
OPS["debug.watch.set"]["inputSchema"]["properties"].update(enabled={"type":"boolean"},includeClientScripts={"type":"boolean"})
for name,description in {
    "ui.window":"读取本会话 WPF 主窗口标题及操作系统实际前台状态。",
    "ui.focus":"请求恢复并聚焦主窗口，回读 Windows 前台窗口确认结果。",
    "ui.selection":"返回 WPF 公开的选区控件、文字、选中状态与临时元素 ID。",
    "ui.select":"选中 ui.selection 返回的元素，以控件的 IsSelected 核对。",
    "ui.canvas.get":"读取已打开且可见的节点图画布、画布标识、存档节点 ID 和实际选区。",
    "ui.canvas.select":"替换指定画布的节点选区。nodeIds 使用存档节点 ID，空数组清空节点选区。",
    "ui.expand":"展开可见目录，使用 ui.selection 的临时元素 ID。",
    "ui.collapse":"折叠目录，使用 ui.selection 的临时元素 ID。",
    "debug.watch.get":"读取服务端/客户端监听图、日志开关、客户端脚本开关和设置修订号。",
    "debug.watch.set":"整体替换监听图，按当前关卡区分服务端和客户端。默认开启记录，沿用客户端脚本开关。",
    "debug.logs.follow":"首次用空 cursor 建立基线。继续传入返回的 cursor，waitMs 指定等待新归档的毫秒数。",
    "debug.trace.read":"分页读取 editor_logs 或 debug.logs.follow 返回的日志 blob 中实际记录的节点路径与出入引脚。"
}.items():
    OPS[name]["description"]=description
workspace_tools.register(OPS, TOOLS["editor_invoke"]["outputSchema"])
compound_tools.register(OPS, TOOLS["editor_invoke"]["outputSchema"])
signal_tools.register(OPS, operation, TYPES)
for _name, _op in OPS.items():
    _op["contractVersion"] = CONTRACT["contractVersion"]
    _op["requiresWpf"] = _name in workspace_tools.BRIDGE or _name.startswith("ui.")
    if _name in workspace_tools.CANVAS_READS:
        _op["canvasProtocol"] = 3
OPS["graph.export"]["wpfRequiredFor"] = ["png"]
class SnapshotCache:
    # Limit both session count and encoded input size. The decoded Python view
    # also includes indexes and objects, so the latter is not a process limit.
    def __init__(self, max_items=4, max_bytes=32*1024**2):
        self.items=OrderedDict()
        self.max_items=max_items
        self.max_bytes=max_bytes
        self.size=0
        self.lock=threading.RLock()

    def get(self,key):
        with self.lock:
            if key not in self.items:return None
            self.items.move_to_end(key)
            return self.items[key][0]

    def pop(self,key,default=None):
        with self.lock:
            if key not in self.items:return default
            value,size=self.items.pop(key)
            self.size-=size
            return value

    def put(self,key,value,size):
        with self.lock:
            self.pop(key)
            if size>self.max_bytes:return
            self.items[key]=(value,size)
            self.size+=size
            while len(self.items)>self.max_items or self.size>self.max_bytes:
                _,(_,cost)=self.items.popitem(last=False)
                self.size-=cost


class LocalReceipts:
    """Caller holds LOCK. Older writes must still be replayable after eviction."""
    def __init__(self,max_items=256,max_bytes=2*1024**2):
        self.recent=OrderedDict()
        self.max_items=max_items
        self.max_bytes=max_bytes
        self.size=0
        self.db=None

    def put(self,key,value):
        data=json.dumps(value,ensure_ascii=False,separators=(",",":")).encode()
        self.recent[key]=data
        self.size+=len(data)

    def get(self,key):
        if key in self.recent:return json.loads(self.recent[key])
        # Spill before the next dispatch. If writing fails, keep the receipt in
        # RAM and reject the next operation before it can change anything.
        if self.db is None and len(self.recent)<self.max_items and self.size<=self.max_bytes:return None
        import sqlite3
        try:
            if self.db is None:
                # An empty filename creates a private temporary database that
                # SQLite removes on close. No persistent MCP identity or path.
                db=sqlite3.connect("",isolation_level=None,check_same_thread=False)
                db.execute("PRAGMA cache_size=-1024")
                db.execute("CREATE TABLE receipts (id TEXT PRIMARY KEY, response BLOB NOT NULL)")
                self.db=db
            while self.recent and (len(self.recent)>=self.max_items or self.size>self.max_bytes):
                old,data=next(iter(self.recent.items()))
                self.db.execute("INSERT INTO receipts VALUES(?,?)",(old,data))
                del self.recent[old]
                self.size-=len(data)
            row=self.db.execute("SELECT response FROM receipts WHERE id=?",(key,)).fetchone()
            return json.loads(row[0]) if row else None
        except sqlite3.Error as exc:
            raise Failure("RECEIPT_STORE","无法核对当前进程的幂等回执，请检查临时目录。") from exc

    def close(self):
        if self.db is not None:self.db.close()
        self.db=None
        self.recent.clear()
        self.size=0


CACHE=SnapshotCache()
LOCAL_RECEIPTS=LocalReceipts()
atexit.register(LOCAL_RECEIPTS.close)
LOCK=threading.RLock()

def validate(schema,data):
    error=next(Draft202012Validator(schema).iter_errors(data),None)
    if error:raise Failure("INVALID_ARGUMENT",".".join(str(x) for x in error.absolute_path)+": "+error.message)

def paged(items,a,scope):
    filters={k:v for k,v in a.items() if k not in ("cursor","pageSize")}
    signature=digest(json.dumps([scope,filters],sort_keys=True,ensure_ascii=False).encode())[:24]
    start=0
    if a.get("cursor"):
        parts=a["cursor"].split(".")
        if len(parts)!=2 or parts[0]!=signature or not parts[1].isdecimal():raise Failure("STALE_CURSOR","游标或修订已变化")
        start=int(parts[1])
    end=start+a.get("pageSize",100)
    result={"items":items[start:end],"total":len(items)}
    if end<len(items):result["nextCursor"]=signature+"."+str(end)
    return result

def snapshot(instance,expected=None):
    info=checked(pipe_call(instance,"info"))
    if expected and info["revision"]!=expected.lower():raise Failure("REVISION_CONFLICT","当前修订为 "+info["revision"])
    prior=CACHE.get(instance)
    if prior and prior.revision==info["revision"]:return prior
    result=checked(pipe_call(instance,"snapshot",expectedRevision=info["revision"]))
    view=Snapshot(result)
    CACHE.put(instance,view,sum(len(p["body"]) for p in result["data"]["packets"]))
    return view

def view_result(view,data):
    cursor=data.get("nextCursor")
    return ok(data,session=view.session,revision=view.revision,**({"nextCursor":cursor} if cursor else {}))

def compile_steps(steps):
    compiled=[]
    for step in steps:
        op=step["operation"]
        if op not in OPS or not OPS[op]["transactional"]:raise Failure("UNSUPPORTED_OPERATION",op)
        args=step["arguments"]
        def placeholders(value,schema):
            if isinstance(value,dict) and set(value)=={"$ref"}:
                if not isinstance(value["$ref"],str):raise ValueError("$ref 必须是字符串")
                return "0" if schema==ID else "bound"
            if isinstance(value,dict):
                return {k:placeholders(v,schema.get("properties",{}).get(k,{})) for k,v in value.items()}
            if isinstance(value,list):return [placeholders(v,schema.get("items",{})) for v in value]
            return value
        schema=OPS[op]["inputSchema"]
        validate(schema,placeholders(args,schema))
        compiled.append(dict(step,operation=op,arguments=args))
    return compiled

def server_report_summary(record):
    """Summarize 7.3's 1026.f4. Counts are samples in this archive, not anomaly counts."""
    groups = values(record, 4)
    if not groups:
        return {"present": False, "windows": 0}
    windows = [w for group in groups for w in values(group, 1)]
    ids, spans = set(), []
    graphs = nodes = images = 0
    for window in windows:
        begin, end = num(window, 3), num(window, 4)
        if end < begin:
            raise ValueError("服务器采样结束早于开始")
        spans.append((begin, end))
        images += int(any(values(window, 5)))
        for graph in values(window, 2):
            graphs += 1
            nodes += len(values(graph, 3))
            for key in values(graph, 2):
                if num(key, 2):
                    ids.add(num(key, 2))
    return {"present": True, "windows": len(windows), "graphRows": graphs, "nodeRows": nodes,
            "graphIds": [str(i) for i in sorted(ids)], "screenshots": images,
            "beginMs": min((a for a, _ in spans), default=None),
            "endMs": max((b for _, b in spans), default=None)}


def signal_list(view):
    doc=view.documents.get(("0","300","1","1073741825"))
    records=values(only(only(doc,24),1),3) if doc else []
    return {"signals":[{"name":readable(only(r,3)),"parameters":[{"name":readable(only(p,1)),"type":str(num(p,2))}
                        for p in values(r,4)],"recordBase64":encode(r)} for r in records]}

def sidecar_records(a, action):
    info=checked(pipe_call(a["session"],"info",withLoadLimits=action=="editor_reports"))
    wanted=None
    if a.get("graph"):
        view=snapshot(a["session"],info["revision"])
        wanted=debug.graph_id(view,a["graph"])
    return archive_records(a,action,info,wanted,content.immutable)


def archive_records(a, action, info, wanted, store, *, byte_limit=None):
    path=info["data"]["accountDirectory"]
    folder=Path(path)/("Beyond_Debug_Log" if action=="editor_logs" else "Beyond_Performance_Report") if path else None
    result=[]
    def read_record(f):
        if f.is_symlink() or (hasattr(f,"is_junction") and f.is_junction()):
            raise Failure("UNSAFE_PATH","日志文件链接已变化")
        data=f.read_bytes();size=int.from_bytes(data[4:8],"big")
        if len(data)<8 or size<=0 or len(data)<size+8:
            raise Failure("INVALID_RECORD",f.name)
        return data[8:8+size]
    for f in sorted(folder.glob("*.gia")) if folder and folder.is_dir() else []:
        if f.is_symlink() or (hasattr(f,"is_junction") and f.is_junction()):continue
        record=read_record(f);rid=digest(record)
        if a.get("reportId") not in (None,rid,f.name):continue
        if wanted is not None:
            rows=debug.matching_rows(record,wanted,a.get("query",""),f.name)
            if rows:
                result.append({"file":f.name,"id":rid,"matchedRows":len(rows),"graph":a["graph"]})
            continue
        if a.get("query") and a["query"].casefold() not in f.name.casefold() and a["query"].encode() not in record:continue
        item = {"file":f.name,"id":rid}
        if action=="editor_reports":
            try:
                item["server"] = server_report_summary(record)
            except (ValueError, IndexError, TypeError) as exc:
                item["server"] = {"error": str(exc)}
        result.append(item)
    page=paged(result,a,digest(json.dumps([info["revision"],result]).encode()))
    # Materialize this page only. Avoid evicting earlier blobs before the caller
    # can read them, and do not return a stale file under its old digest.
    sizes={}
    def keep(body):
        sizes[digest(body)]=len(body)
        if byte_limit is not None and (sum(sizes.values())>byte_limit or len(sizes)>1024):
            raise Failure("PAYLOAD_TOO_LARGE","本页日志超过在线缓存容量，请减小 pageSize")
        return store(body)
    for item in page["items"]:
        record=read_record(folder/item["file"])
        if digest(record)!=item["id"]:raise Failure("REVISION_CONFLICT","日志在读取过程中已变化，请重新查询")
        if wanted is not None:
            rows=debug.matching_rows(record,wanted,a.get("query",""),item["file"])
            item["sourceBlob"]=keep(record)
            record=b"".join(message(1,row) for row in rows)
        item["blob"]=keep(record)
    if action=="editor_reports" and "loadLimits" in info["data"]:
        page["loadLimits"]=info["data"]["loadLimits"]
    if wanted is not None:
        page["scope"]="account log archive, graph ID resolved against current level catalog"
    return ok(page,session=a["session"],revision=info["revision"])

def handle(name,a):
    if name not in TOOLS:raise Failure("UNKNOWN_TOOL",name)
    validate(TOOLS[name]["inputSchema"],a)
    if name in {"editor_open","editor_close","editor_blob_write","knowledge_update"} or (
            name=="editor_invoke" and a["operation"]=="graph.export" and a.get("requestId")):
        with LOCK:
            request=digest(json.dumps([a.get("session"),a["requestId"]]).encode())
            mark=digest(json.dumps([name,a],sort_keys=True,ensure_ascii=False).encode())
            saved=LOCAL_RECEIPTS.get(request)
            if saved is not None:
                old,r=saved
                if old!=mark:raise Failure("REQUEST_ID_REUSED","请求标识已用于其他参数")
                return r
            r=dispatch(name,a)
            if r["status"]=="ok":LOCAL_RECEIPTS.put(request,(mark,r))
            return r
    return dispatch(name,a)

def dispatch(name,a):
    if name=="editor_sessions":
        data={"sessions":sessions()}
        if a.get("includeLevels"):
            from level_index import index_levels
            data["projects"]=index_levels()
        return ok(data)
    if name=="editor_open":
        if "levelPath" not in a:
            from level_index import index_levels
            match=[row for account in index_levels()["accounts"] if account["uid"]==a["uid"]
                   for row in account["levels"] if row["levelId"]==a["levelId"]]
            if not match:raise Failure("NOT_FOUND","该账号没有此关卡")
            a=dict(a,levelPath=match[0]["levelPath"])
        info=launch(a);return ok(info,session=info["instance"],revision=info["revision"])
    if name=="knowledge_sources":
        return ok({"toolbox":str(content.KB),"updater":str(content.UPDATER),"sourceVersions":content.versions(),
                   "indexedVersions":sorted({v for v,_,_ in content.documents()})})
    if name=="knowledge_update":return ok(content.update_knowledge(a))
    if name=="knowledge_read":return ok(content.knowledge_read(a))
    if name=="knowledge_search":
        rows=content.search(a);return ok(paged(rows,a,digest(json.dumps(rows,ensure_ascii=False).encode())))
    if name=="editor_blob_read":return ok(content.read_blob(a))
    if name=="editor_blob_write":return ok(content.write_blob(a))
    instance=a.get("session",a.get("instance"))
    if name=="editor_attach":return pipe_call(instance,"info")
    if name=="editor_close":
        result=pipe_call(instance,"close",requestId=a["requestId"])
        if result["status"]=="ok":CACHE.pop(instance,None)
        return result
    if name in ("editor_operations","editor_describe"):
        info=checked(pipe_call(instance,"info"))
        def capability(entry):
            op = entry["operation"]
            if op in workspace_tools.CANVAS_READS and info["data"].get("canvasProtocol",0)<3:
                return dict(entry,available=False,reason="需要 v1.16.0-beta.1 的宿主及画布扩展，请关闭旧会话后重开")
            if op=="graph.diagnostics" and not info["data"].get("graphInventory"):
                return dict(entry,available=False,reason="目录诊断需要支持关卡图索引的宿主 r3.25")
            if op in {"pin.set", "node.instantiate"} and info["data"].get("pinProtocol",0)<2:
                return dict(entry,available=False,reason="请在 v1.16.0-beta.1 或更新的本地服务上使用此契约")
            if entry["operation"] in workspace_tools.BRIDGE and (
                    info["data"].get("canvasProtocol",0)<2 or not info["data"].get("wpfRegistered")
                    or not info["data"].get("connections")):
                return dict(entry,available=False,reason="需要 r3.25 宿主及已连接的 r1.16.0 离线 WPF")
            if entry["operation"].startswith("ui.canvas.") and not info["data"].get("canvasProtocol"):
                return dict(entry,available=False,reason="画布选区需要 r3.12 宿主和随包画布组件")
            if entry["domain"]=="ui" and not (info["data"].get("wpfRegistered") and info["data"]["connections"]):
                return dict(entry,available=False,reason="需要 r3.11 宿主和已连接的 WPF 窗口")
            if entry["operation"]=="debug.watch.set" and "wpfRegistered" not in info["data"]:
                return dict(entry,available=False,reason="需要 r3.11 宿主")
            return entry
        if name=="editor_operations":
            data=paged([capability(r) for r in OPS.values() if a.get("domain",r["domain"])==r["domain"]
                        and a.get("service","") in r["binding"]],{"pageSize":len(OPS),**a},info["data"]["backend"])
            data["tools"]=list(TOOLS);data["backend"]=info["data"]["backend"]
        else:
            if a["operation"] not in OPS:raise Failure("UNSUPPORTED_OPERATION",a["operation"])
            data=capability(OPS[a["operation"]])
        return ok(data,session=instance,revision=info["revision"])
    if name=="editor_invoke":
        op=a["operation"];args=a["arguments"]
        if op not in OPS:raise Failure("UNSUPPORTED_OPERATION",op)
        validate(OPS[op]["inputSchema"],args)
        if op=="graph.families":
            info=checked(pipe_call(instance,"info"))
            return ok(dict(items=graph_index.registry(),total=len(GRAPH_REGISTRY)),
                      session=instance,revision=info["revision"])
        if op=="graph.diagnostics":
            view=snapshot(instance,a.get("expectedRevision"))
            inventory=checked(pipe_call(instance,"graph.inventory",expectedRevision=view.revision))["data"]["items"]
            return view_result(view,graph_index.diagnostics(view,inventory,args,paged))
        if op=="pin.list":
            info=checked(pipe_call(instance,"info"))
            if info["data"].get("pinProtocol",0)>=2:
                return pipe_call(instance,op,**args,expectedRevision=a.get("expectedRevision",info["revision"]))
            view=snapshot(instance,a.get("expectedRevision"))
            return view_result(view,workspace_tools.pins(view,args))
        if op in workspace_tools.FOLDERS or op in compound_tools.READS or op in ("signal.get","signal.references"):
            view=snapshot(instance,a.get("expectedRevision"))
            if op in workspace_tools.FOLDERS:
                result=workspace_tools.directory_view(view,op,args,paged)
            elif op in compound_tools.READS:
                result=compound_tools.read(view,op,args)
            else:
                result=signal_tools.read(view,op,args)
            return view_result(view,result)
        if op=="graph.export" and Path(args["destination"]).suffix.lower()!=".png":
            if not a.get("requestId") or not a.get("expectedRevision"):
                raise Failure("INVALID_ARGUMENT","导出需要 expectedRevision 和 requestId")
            view=snapshot(instance,a["expectedRevision"])
            return view_result(view,workspace_tools.export_file(view,args))
        if op in ("validation.run","backup.list"):
            ctx={"expectedRevision":a["expectedRevision"]} if a.get("expectedRevision") else {}
            result=checked(pipe_call(instance,op,**ctx))
            data=result["data"]
            if op=="backup.list":
                result["data"]=paged(data["items"],args,digest(json.dumps(data["items"],sort_keys=True).encode()))
            else:
                visible=[r for r in data["results"] if r["category"]==args.get("category",r["category"])]
                offset=args.get("offset",0)
                data.update(total=len(visible),results=visible[offset:offset+args.get("limit",len(visible))])
            return result
        if op.startswith("ui.") or op in workspace_tools.BRIDGE or op in workspace_tools.HOST or op in ("debug.watch.set","graph.export"):
            write=OPS[op]["write"] or (op=="graph.capture" and "destination" in args)
            if write and not (a.get("requestId") and a.get("expectedRevision")):
                raise Failure("INVALID_ARGUMENT","写操作需要 expectedRevision 和 requestId")
            ctx={k:a[k] for k in ("expectedRevision","requestId") if k in a}
            result=pipe_call(instance,"setWatches" if op=="debug.watch.set" else op,**args,**ctx)
            if result["status"]=="ok" and op=="backup.restore" and not args.get("preview"):
                CACHE.pop(instance,None)
            return result
        if op=="debug.watch.get":
            ctx={"expectedRevision":a["expectedRevision"]} if "expectedRevision" in a else {}
            result=checked(pipe_call(instance,"logSettings",**ctx))
            data=result["data"]
            data.update(debug.watch_lists(decoded(data.pop("requestBase64"))))
            return result
        if op=="debug.trace.read":
            info=checked(pipe_call(instance,"info"))
            if a.get("expectedRevision",info["revision"])!=info["revision"]:raise Failure("REVISION_CONFLICT","关卡修订已变化")
            data=debug.trace_page(content.blob_path(args["resource"]).read_bytes(),args["offset"],args["limit"])
            return ok(data,session=instance,revision=info["revision"])
        if op=="debug.logs.follow":
            info=checked(pipe_call(instance,"info"))
            data=debug.follow(info["data"]["accountDirectory"],instance,args["cursor"],args["waitMs"])
            latest=checked(pipe_call(instance,"info"))
            if a.get("expectedRevision",latest["revision"])!=latest["revision"]:raise Failure("REVISION_CONFLICT","关卡修订已变化")
            return ok(data,session=instance,revision=latest["revision"])
        if op in ALIASES:
            tool=ALIASES[op][0];props=TOOLS[tool]["inputSchema"]["properties"];forward=dict(args,session=instance)
            if "expectedRevision" in a:
                for field in ("revision","expectedRevision"):
                    if field in props:forward[field]=a["expectedRevision"]
            if "requestId" in props and "requestId" in a:forward["requestId"]=a["requestId"]
            return handle(tool,forward)
        if op=="folder.list":
            v=snapshot(instance,a.get("expectedRevision"))
            return view_result(v,{"folders":[dict(f,entries=[graph_index.describe_entry(v,f,e) for e in f["entries"]])
                                              for f in v.folders]})
        if op=="asset.catalog":
            r=pipe_call(instance,"catalog")
            if r["status"]=="ok":
                for f in r["data"]["files"]:f["uri"]="editor://packages/"+f["sha256"]
            return r
        if op=="log.settings.get":return pipe_call(instance,"logSettings")
        if op=="catalog.read":
            view=snapshot(instance,a.get("expectedRevision"))
            return view_result(view,{"bootstrap":content.immutable(view.context)})
        if op=="signal.list":
            view=snapshot(instance,a.get("expectedRevision"))
            return view_result(view,signal_list(view))
        if op=="script.read":
            view=snapshot(instance,a.get("expectedRevision"));doc=view.documents.get(("0","30","0",args["id"]))
            if doc is None:raise Failure("NOT_FOUND","未知脚本")
            record=only(only(doc,30),1)
            return view_result(view,{"name":readable(only(record,2)),"path":readable(next(iter(values(record,3)),b"")),
                               "source":readable(next(iter(values(record,5)),b"")),"record":content.immutable(record)})
        if op=="prefab.preview":return pipe_call(instance,"prefabPreview",id=args["id"])
        if not a.get("requestId") or not a.get("expectedRevision"):
            raise Failure("INVALID_ARGUMENT","写操作需要 expectedRevision 和 requestId")
        if op=="log.settings.set":return pipe_call(instance,"setLogSettings",**args,expectedRevision=a["expectedRevision"],requestId=a["requestId"])
        return pipe_call(instance,"transaction",changes=compile_steps([{"operation":op,"arguments":args}]),expectedRevision=a["expectedRevision"],requestId=a["requestId"])
    if name in ("editor_transaction","editor_graph_edit"):
        steps=a.get("changes",a.get("edits"))
        if name=="editor_graph_edit":
            if any((s["operation"].split(".")[0] not in {"node","pin","edge","variable","graph"} and
                    s["operation"] not in {"signal.place","compound.extract"}) or s["operation"]=="graph.create" for s in steps):
                raise Failure("INVALID_ARGUMENT","graph_edit 操作必须作用于所选节点图")
            steps=[dict(s,arguments={**s["arguments"],**a["graph"]}) for s in steps]
        return pipe_call(instance,"transaction",changes=compile_steps(steps),expectedRevision=a["expectedRevision"],requestId=a["requestId"],preview=a.get("preview",False))
    if name=="editor_asset_import":
        match=re.fullmatch(r"editor://(packages|blobs)/([a-f0-9]{64})",a["package"])
        if not match:raise Failure("INVALID_ARGUMENT","请选择 asset.catalog 返回的包或已完成上传的 blob")
        if any(k in a for k in ("displayName","category","folderId")):
            raise Failure("UNSUPPORTED_OPTION","当前 DoImport 支持原生默认页签；请省略自定义命名或目标页签")
        result=pipe_call(instance,"import",sha256=match[2],uploaded=match[1]=="blobs",catalogRevision=a["catalogRevision"],
                         expectedRevision=a["expectedRevision"],requestId=a["requestId"])
        if result["status"]=="ok":
            mappings=result["data"].pop("resourceMap")
            result["data"]["mappedKeys"]=len(mappings)
            result["data"]["reusedDefinitions"]=sum(m["reusedDefinition"] for m in mappings)
            result["data"]["mappingBlob"]=content.immutable(json.dumps(mappings,separators=(",",":")).encode())
        return result
    if name=="editor_script_export":
        k=a["script"]
        if (k["domain"],k["kind"],k["subtype"])!=("0","30","0"):raise ValueError("需要客户端脚本资源键")
        default=content.DATA/"exports"/(digest(json.dumps([instance,a["requestId"]]).encode())+".gia")
        path=Path(a.get("destination",default))
        if not path.is_absolute():raise ValueError("destination 必须为绝对路径")
        if path==default:path.parent.mkdir(parents=True,exist_ok=True)
        r=pipe_call(instance,"export",path=str(path),id=k["id"],expectedRevision=a["revision"],requestId=a["requestId"])
        if r["status"]=="ok":
            data=path.read_bytes()
            if digest(data)!=r["data"]["sha256"]:raise Failure("EXPORT_CHANGED","导出文件已被替换")
            r["data"]["blob"]=content.immutable(data)
        return r
    if name in ("editor_logs","editor_reports"):return sidecar_records(a,name)
    v=snapshot(instance,a.get("revision"))
    return read_snapshot(name,a,v,content.immutable,allow_canvas=True)


def read_snapshot(name,a,v,store,*,allow_canvas=False):
    """Shared decoding only. Online callers supply their own snapshot and in-memory blob store."""
    if name=="editor_resources":
        allowed=None
        if "folderId" in a or "category" in a:
            page_types={7900:(30,0),100:(1,1),200:(1,2),2700:(1,1),2500:(1,1),3300:(1,1),1700:(1,2),4100:(1,15),4600:(1,15)}
            allowed=set()
            for folder in v.folders:
                if any(key in a and a[key]!=folder[column] for key,column in (("category","category"),("folderId","id"))):
                    continue
                for entry in folder["entries"]:
                    family=graph_index.BY_PAGE.get(entry["page"])
                    if family:
                        graph=v.graphs.get((family,entry["id"]))
                        if graph and graph_index.BY_CATEGORY.get(folder["category"])==family and graph_index.ordinary(graph[1]):
                            allowed.add(graph[0])
                    else:
                        kind,sub=page_types.get(int(entry["page"]),(1,3))
                        allowed.add(("0",str(kind),str(sub),entry["id"]))
        rows=[]
        for k,d in v.documents.items():
            title=v.names.get(k,"")
            if allowed is not None and k not in allowed:continue
            if a.get("kind",k[1])!=k[1] or a.get("subtype",k[2])!=k[2]:continue
            if a.get("family") and v.graphs.get((a["family"],k[3]),(None,None))[0]!=k:continue
            if a.get("query","").casefold() not in (title+" "+k[3]).casefold():continue
            rows.append({"key":keydict(k),"name":title,"size":len(d),"uri":v.uri(k)})
        return view_result(v,paged(rows,a,v.revision))
    if name=="editor_graph_get":
        k,row=v.graph(**{"family":a["graph"]["family"],"id_":a["graph"]["id"]});g=only(row,1)
        source="saved"
        mode=a.get("view","saved" if "revision" in a else "auto")
        if allow_canvas and mode!="saved":
            response=pipe_call(v.session,"graph.capture",**a["graph"],expectedRevision=v.revision)
            if response["status"]=="ok":
                g=decoded(response["data"]["nativeGraphBase64"])
                # Keep the outer row fields for binary round trips.
                row=b"".join(message(1,g) if f==1 else message(f,x) if w==2 else
                             number(f,x) if w==0 else uint((f<<3)|w)+x for f,w,x in fields(row))
                source="live"
            elif mode=="live" or response["error"]["code"] not in {"NO_WPF","OPERATION_FAILED"}:
                checked(response)
        nodes=values(g,3)
        if "nodeIds" in a:
            ids=set(a["nodeIds"]);nodes=[n for n in nodes if str(num(n,1)) in ids]
        graphHash=digest(g)
        part=paged(nodes,a,v.revision+source+graphHash);part["items"]=[node_info(n) for n in part["items"]]
        title=readable(next(iter(values(g,2)),b""))
        return view_result(v,dict(**part,key=keydict(k),name=title,record=store(row),
                                   source=source,graphSha256=graphHash,
                                   variables=[encode(z) for z in values(g,6)],edges=[encode(z) for z in values(g,4)]))
    k=tuple(a["key"][f] for f in ("domain","kind","subtype","id"))
    if k not in v.documents:raise Failure("NOT_FOUND","未找到资源键")
    if name=="editor_references":
        direction=a.get("direction","both")
        rows=[{"from":keydict(x),"to":keydict(y),"field":f} for x,y,f in sorted(v.edges)
              if x==k and direction in ("outgoing","both") or y==k and direction in ("incoming","both")]
        return view_result(v,dict(**paged(rows,a,v.revision),indexed=["document dependencies","graph definitions","typed entity/graph pins","signal roles",
                            "prefab/instance mounts","instance prefab","widget tree","compound implementations","struct definitions"]))
    if name=="editor_resource_get":
        d=v.documents[k];data={"key":keydict(k),"name":v.names.get(k,""),"record":store(d)}
        if a.get("format","json")=="json":data["fields"]=wire_fields(d)
        return view_result(v,data)
    raise Failure("UNSUPPORTED_OPERATION",name)
