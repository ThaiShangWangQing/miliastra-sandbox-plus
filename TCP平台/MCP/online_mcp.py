"""Miliastra Sandbox Plus online adapter for the WPF editor."""
from pathlib import Path
import argparse
import asyncio
import json
import os
import re
import sys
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
    "ui.locate":"按 family、id、nodeId 定位节点",
    "validation.open":"打开内容校验并检查",
    "validation.get":"分页查看已打开的内容校验结果",
    "validation.refresh":"刷新校验结果",
    "validation.jump":"跳到校验结果中的节点图或节点",
    "validation.close":"隐藏内容校验",
    "graph.layout":"整理全图或 nodeIds 所列节点",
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
def call(pid, action, session=None, args=None):
    if type(pid) is not int or not 0<pid<=0xffffffff:raise ValueError("无效进程编号")
    args=args or {}
    if action!="session.info":
        if action not in OPERATIONS:raise ValueError("未知的在线编辑操作")
        if not re.fullmatch("[0-9a-f]{32}",session or ""):raise ValueError("请先查询当前在线会话")
    if not isinstance(args,dict):raise ValueError("操作参数应为对象")
    reply=request_pipe(PREFIX+str(pid),dict(Action=action,Session=session,Canvas=args.get("canvas"),
                                              Nodes=args.get("nodes"),Arguments=args))
    if "error" in reply:raise ValueError(reply["error"])
    return reply

def sessions():
    available=[]
    for p in os.listdir("//./pipe/"):
        if p.startswith(PREFIX) and p[len(PREFIX):].isdecimal():
            try:available.append(call(int(p[len(PREFIX):]),"session.info"))
            except (ValueError,OSError,Failure):continue
    return available

def invoke(name,args):
    if name=="online_sessions":return dict(sessions=sessions())
    if name=="online_operations":return dict(operations=OPERATIONS)
    if name!="online_invoke":raise ValueError("未知工具")
    return call(args["pid"],args["operation"],args["session"],args.get("arguments"))

def tool(name,description,properties):
    return dict(name=name,description=description,inputSchema=dict(type="object",properties=properties,
        required=[k for k in properties if k!="arguments"],additionalProperties=False),
        annotations=dict(readOnlyHint=name!="online_invoke",destructiveHint=name=="online_invoke",openWorldHint=False))
TOOLS=[
    tool("online_sessions","查询正在运行的千星沙箱 Plus 游戏会话。重连或切关后重新查询。",{}),
    tool("online_operations","列出可调用的原生窗口和画布操作。",{}),
    tool("online_invoke","通过 WPF 在当前游戏关卡中操作。图编号 family 和 id、节点编号 nodeId 使用十进制字符串。编辑默认留在画布，save=true 向游戏请求保存。",
         dict(pid={"type":"integer","minimum":1},session={"type":"string","pattern":"^[0-9a-f]{32}$"},
              operation={"type":"string","enum":list(OPERATIONS)},arguments={"type":"object"})),
]
async def list_tools(ctx,params):
    return types.ListToolsResult(tools=[types.Tool.model_validate(t)for t in TOOLS])

async def call_tool(ctx,params):
    try:
        response={"status":"ok","data":await asyncio.to_thread(invoke,params.name,params.arguments or {})}
    except (KeyError,TypeError,ValueError,OSError,Failure) as exc:
        response={"status":"error","error":str(exc)}
    return types.CallToolResult(content=[types.TextContent(type="text",text=json.dumps(response,ensure_ascii=False))],
                                structuredContent=response,isError=response["status"]=="error")
server=Server("beyond-online-editor",version="1.1.0",on_list_tools=list_tools,on_call_tool=call_tool)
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
