"""Miliastra Sandbox Plus online adapter for the WPF editor."""
from pathlib import Path
import argparse
import asyncio
import json
import os
import re
import sys
from urllib.parse import parse_qs, urlsplit
sys.path.insert(0,str(Path(__file__).resolve().parent))
import mcp_types as types
from mcp.server.lowlevel import Server
from mcp.server.stdio import stdio_server
from editor_host import Failure, request_pipe

PREFIX = "MiliastraOnline-"
OPERATIONS = {
    "get":"列出可见画布、节点和选区",
    "set":"按 canvas 和 nodes 设置选区",
    "ui.open":"打开资源窗口或按 family、id 打开节点图",
    "ui.focus":"请求恢复并聚焦在线编辑器主窗口。",
    "ui.select":"选择可见的节点图目录，element 取自 ui.selection 返回的 items。",
    "ui.expand":"展开可见的节点图目录，element 取自 ui.selection 返回的 items。",
    "ui.collapse":"折叠可见的节点图目录，element 取自 ui.selection 返回的 items。",
    "ui.locate":"按 family、id、nodeId 定位节点",
    "validation.open":"打开内容校验并检查",
    "validation.get":"分页查看已打开的内容校验结果",
    "validation.refresh":"刷新校验结果",
    "validation.jump":"跳到校验结果中的节点图或节点",
    "validation.close":"隐藏内容校验",
    "graph.layout":"整理全图或 nodeIds 所列节点",
    "node.move":"移动可见节点并记录撤销。传 family、id、nodeId、position 和可选的 expectedPosition 检查同节点移动冲突。",
    "graph.current":"读取当前可见画布的 family、id、compound、canvas 和选区，可用 canvas 或 family+id 指定。",
    "graph.capture":"读取当前画布的未保存正文，指定 destination 则导出完整 PNG，不覆盖已有文件。",
    "graph.introspect":"分页读取当前画布节点和引脚，可选 nodeIds、offset、limit（最大 500）。",
    "graph.undo":"撤销",
    "graph.redo":"重做",
    "graph.comment.list":"读取画布注释",
    "graph.comment.create":"新建注释",
    "graph.comment.update":"更新注释",
    "graph.comment.delete":"删除注释",
    "graph.export":"按 destination 导出 PNG、JSON 或 GIA，不覆盖已有文件",
    "graph.save":"调用原生保存。saveRequested 表示已请求，游戏落盘需另行确认",
}

import subprocess
from copy import deepcopy
from editor_tools import validate
import online_read as reads
import online_edit as edits

# Keep the original editing tools. The query endpoint has a different action
# allowlist and schema. Never forward its caller-provided operation to a writer.
for key in sorted(reads.READS):
    OPERATIONS.setdefault(key,reads.description(key))
for key in sorted(edits.SCHEMAS):
    OPERATIONS[key]=edits.DESCRIPTIONS.get(key,reads.description(key))
OPERATIONS["graph.edit"]="在同一已打开的普通图上批量编辑。支持预演、修订检查和原生保存。"
OPERATIONS["script.reload"]="调用 WPF 原生脚本同步命令。脚本源文件和关卡内保存的正文分别用 script.get、script.read 检查。"
OPERATIONS["debug.watch.set"]="提交日志面板监听选区，settingsRevision 取自 debug.watch.live。observed 仅确认 WPF 面板，重连后请重新核对。"
OPERATIONS["ui.canvas.select"]="选择已打开画布中的节点，使用 canvas 和 nodeIds。"
NAVIGATION={"ui.focus","ui.select","ui.expand","ui.collapse","ui.canvas.select"}

def call(pid, action, session=None, args=None):
    if type(pid) is not int or not 0<pid<=0xffffffff:raise ValueError("无效进程编号")
    if action!="session.info":
        if action not in OPERATIONS and action not in ("graph.comment.read","canvas.project"):raise ValueError("未知的在线编辑操作")
        if not re.fullmatch("[0-9a-f]{32}",session or ""):raise ValueError("请先查询当前在线会话")
    if args is None:args={}
    if not isinstance(args,dict):raise ValueError("操作参数应为对象")
    if action in NAVIGATION:
        validate(reads.OPS[action]["inputSchema"],args)
    if action=="ui.canvas.select":
        action="set"
        args={"canvas":args["canvas"],"nodes":args["nodeIds"]}
    reply=request_pipe(PREFIX+str(pid),dict(Action=action,Session=session,Canvas=args.get("canvas"),
                                              Nodes=args.get("nodes"),Arguments=args))
    if "error" in reply:
        reason=str(reply["error"])
        code="SESSION_MISMATCH" if action=="session.check" else "WPF_ERROR"
        if "EDIT_CONFLICT" in reason:code="EDIT_CONFLICT"
        raise Failure(code,reason)
    return reply

def sessions():
    available=[]
    for p in os.listdir("//./pipe/"):
        if p.startswith(PREFIX) and p[len(PREFIX):].isdecimal():
            try:available.append(reads.public(call(int(p[len(PREFIX):]),"session.info")))
            except (ValueError,OSError,Failure):continue
    return available

def query(pid,session,op,args,revision=None):
    if op not in reads.READS:raise Failure("READ_ONLY","只读入口拒绝该操作")
    validate(reads.SCHEMAS[op],args)
    return reads.Query(call,pid,session,revision).query(op,args)

def invoke(name,args):
    if name not in BY_NAME:raise Failure("UNKNOWN_TOOL",name)
    validate(BY_NAME[name]["inputSchema"],args)
    if name=="online_sessions":return dict(status="ok",data=dict(sessions=sessions()),source="live")
    if name=="online_operations":
        return dict(status="ok",source="static",data=dict(operations=OPERATIONS,readOnlyOperations=sorted(reads.READS),
                      requiresSave=sorted(reads.SAVED),canvasOperations=sorted(edits.BATCH),
                      nativeOperations=sorted(edits.NATIVE),total=len(OPERATIONS)))
    if name=="online_describe":
        op=args["operation"]
        entry=reads.describe(op) if op in reads.READS else dict(operation=op,description=OPERATIONS[op],readOnly=False)
        if op in NAVIGATION:entry["inputSchema"]=reads.OPS[op]["inputSchema"]
        if op in edits.SCHEMAS:entry["inputSchema"]=edits.SCHEMAS[op]
        if op=="graph.edit":entry["inputSchema"]=edits.BATCH_SCHEMA
        if op in edits.CANVAS or op=="graph.edit":
            entry.update(target="visibleCanvas",preview=True,save="request",atomicScope="singleGraph")
        if op=="graph.capture":
            entry["invokeOnly"]="使用 online_invoke 且提供 destination 时会写入新的 PNG 文件。online_query 禁止文件导出。"
        return dict(status="ok",data=entry,source="static")
    if name in reads.KNOWLEDGE:
        if name=="knowledge_sources":
            value=dict(sourceVersions=reads.content.versions(),indexedVersions=sorted({v for v,_,_ in reads.content.documents()}))
        elif name=="knowledge_search":
            rows=reads.content.search(args)
            value=reads.paged(rows,args,reads.digest(json.dumps(rows,sort_keys=True).encode()))
        elif name=="knowledge_read":value=reads.content.knowledge_read(args)
        else:value=reads.content.update_knowledge(dict(args,mode="preview"))
        return dict(status="ok",data=value,source="knowledge")
    target=args['pid'],args['session']
    if name=="online_graph_edit":
        data=edits.change(call,*target,"graph.edit",{k:v for k,v in args.items() if k not in ("pid","session")})
        return dict(status="ok",source="live",data=data)
    if name in reads.ALIASES:
        op=reads.ALIASES[name]
        params={k:v for k,v in args.items() if k not in ("pid","session","revision")}
    else:
        op=args["operation"]
        params=args.get("arguments",{})
    if name=="online_invoke" and (op in edits.SCHEMAS or op=="graph.edit"):
        return dict(status="ok",data=edits.change(call,*target,op,params),source="live")
    if name=="online_invoke" and (op not in reads.READS or (op=="graph.capture" and "destination" in params)):
        return dict(status="ok",data=call(target[0],op,target[1],params),source="live")
    return query(*target,op,params,args.get("revision"))

def tool(name,description,spec,readonly=True):
    return dict(name=name,description=description,inputSchema=spec,annotations=dict(
        readOnlyHint=readonly,destructiveHint=not readonly,openWorldHint=False))

def request_schema(ops,query_only=False):
    props=dict(reads.BIND,operation={"type":"string","enum":sorted(ops)},arguments={"type":"object"})
    if query_only:props.update(revision=reads.REV)
    return reads.schema(props,["pid","session","operation"])

TOOLS=[
    tool("online_sessions","查询正在运行的在线编辑器会话。切关或重连后重新读取。",reads.schema()),
    tool("online_operations","列出操作、只读白名单和需要本地存档的操作。",reads.schema()),
    tool("online_describe","读取操作说明、参数要求和预演能力。",reads.schema(
        {"operation":{"type":"string","enum":sorted(OPERATIONS)}},["operation"])),
    tool("online_query","仅读取，不执行保存、文件导出、界面编辑或切换。source 为 live、saved、static 或 memory。",
         request_schema(reads.READS,True)),
    tool("online_invoke","操作当前 WPF。画布批量编辑可预演。目录、信号、脚本和定义操作可能立即提交。请先调用 online_describe。",
         request_schema(OPERATIONS),False)
]
TOOLS.append(tool("online_graph_edit",OPERATIONS["graph.edit"],reads.schema(
    dict(**reads.BIND,**edits.BATCH_SCHEMA["properties"]),["pid","session","family","id","changes"]),False))
for name,op in reads.ALIASES.items():
    spec=deepcopy(reads.SCHEMAS[op])
    spec["properties"].update(reads.BIND)
    if op in reads.SAVED|reads.FLEX:spec["properties"]["revision"]=reads.REV
    spec["required"]=list(dict.fromkeys(["pid","session",*spec.get("required",[])]))
    TOOLS.append(tool(name,reads.description(op),spec))
for name in reads.KNOWLEDGE:
    spec=deepcopy(reads.TOOLS[name]["inputSchema"])
    desc=reads.TOOLS[name]["description"]
    if name=="knowledge_update":
        desc="只预览知识库的版本差异，不发布索引。"
        spec["properties"]["mode"]={"const":"preview"}
        spec["required"]=["sourceVersion","targetVersion"]
    TOOLS.append(tool(name,desc,spec))
BY_NAME={t["name"]:t for t in TOOLS}

async def list_tools(ctx,params):
    return types.ListToolsResult(tools=[types.Tool.model_validate(t)for t in TOOLS])

async def call_tool(ctx,params):
    try:
        response=await asyncio.to_thread(invoke,params.name,params.arguments or {})
    except (KeyError,TypeError,ValueError,OSError,Failure,subprocess.TimeoutExpired,IndexError) as exc:
        response={"status":"error","code":getattr(exc,"code","QUERY_FAILED"),"error":str(exc)}
    return types.CallToolResult(content=[types.TextContent(type="text",text=json.dumps(response,ensure_ascii=False))],
                                structuredContent=response,isError=response["status"]=="error")
RESOURCE_TEMPLATES = (
    ("online://sessions/{pid}/{session}/resources/{kind}/{subtype}/{id}?domain={domain}&rev={revision}", "已保存资源"),
    ("online://sessions/{pid}/{session}/graphs/{family}/{id}", "实时普通图"),
    ("online://operations/{operation}", "操作说明"),
    ("editor://knowledge/{version}/{document}", "本地知识文档"),
    ("online://sessions/{pid}/{session}/blobs/{sha256}", "在线会话内存数据块"),
)

async def resources(ctx,params):
    return types.ListResourcesResult(resources=[
        types.Resource(uri="online://sessions",name="在线会话",mimeType="application/json"),
        types.Resource(uri="online://knowledge",name="本地知识库",mimeType="application/json")])

async def templates(ctx,params):
    return types.ListResourceTemplatesResult(resourceTemplates=[
        types.ResourceTemplate.model_validate(dict(uriTemplate=uri,name=name)) for uri,name in RESOURCE_TEMPLATES])

def read_uri(uri):
    u=urlsplit(uri)
    parts=u.path.strip("/").split("/") if u.path.strip("/") else []
    if uri.startswith("editor://knowledge/"):
        value=invoke("knowledge_read",{"resource":uri})
        return types.TextResourceContents(uri=uri,mimeType="text/markdown",text=value["data"]["text"])
    if u.scheme!="online" or u.fragment:raise ValueError("未知的在线资源")
    if u.netloc=="sessions" and not parts:result=invoke("online_sessions",{})
    elif u.netloc=="knowledge" and not parts:result=invoke("knowledge_sources",{})
    elif u.netloc=="operations" and len(parts)==1:result=invoke("online_describe",{"operation":parts[0]})
    elif u.netloc=="sessions" and len(parts)>=4 and parts[0].isdecimal():
        args=dict(pid=int(parts[0]),session=parts[1])
        params=parse_qs(u.query,strict_parsing=True)
        if parts[2]=="graphs" and len(parts)==5:
            result=invoke("online_graph_get",dict(args,graph=dict(family=parts[3],id=parts[4]),view="live"))
        elif parts[2]=="resources" and len(parts)==6:
            key=dict(domain=params.get("domain",["0"])[0],kind=parts[3],subtype=parts[4],id=parts[5])
            if "rev" in params:args["revision"]=params["rev"][0]
            result=invoke("online_resource_get",dict(args,key=key))
        elif parts[2]=="blobs" and len(parts)==4:
            validate(reads.schema(reads.BIND,reads.BIND),args)
            reader=reads.Query(call,**args)
            raw=reader.fetch("online://blobs/"+parts[3])
            if len(raw)>4*1024*1024:raise ValueError("请用 online_blob_read 分块读取超过 4 MiB 的内容")
            if reads.identity(reader.call("session.check"))!=reads.identity(reader.info):
                raise ValueError("会话已切换，请重新查询")
            return types.BlobResourceContents(uri=uri,mimeType="application/octet-stream",blob=reads.encode(raw))
        else:raise ValueError("未知的在线会话资源")
    else:raise ValueError("未知的在线资源")
    return types.TextResourceContents(uri=uri,mimeType="application/json",text=json.dumps(result,ensure_ascii=False,allow_nan=False))

async def read_resource(ctx,params):
    return types.ReadResourceResult(contents=[await asyncio.to_thread(read_uri,str(params.uri))])

server=Server("beyond-online-editor",version="1.3.0",on_list_tools=list_tools,on_call_tool=call_tool,
             on_list_resources=resources,on_list_resource_templates=templates,on_read_resource=read_resource)
async def stdio():
    async with stdio_server() as (reader,writer):
        await server.run(reader,writer,server.create_initialization_options())
if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--transport",choices=["stdio","http"],default="stdio")
    parser.add_argument("--port",type=int,default=8766)
    cfg=parser.parse_args()
    if cfg.transport=="stdio":asyncio.run(stdio())
    else:
        import uvicorn
        uvicorn.run(server.streamable_http_app(host="127.0.0.1",json_response=True),host="127.0.0.1",
                    port=cfg.port,log_level="warning")
