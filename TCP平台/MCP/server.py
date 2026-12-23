"""MCP entry point for the offline WPF editor. Uses the official dual-era SDK."""
import argparse
import asyncio
import json
import logging
from pathlib import Path
import sys
from urllib.parse import urlsplit, unquote, parse_qs

# The generated client commands use Python -I, which omits the script directory.
sys.path.insert(0, str(Path(__file__).resolve().parent))
import mcp_types as types
from mcp.server.lowlevel import Server
from mcp.server.stdio import stdio_server

from editor_host import Failure, encode
from editor_tools import CONTRACT, TOOLS, handle
from editor_content import blob_path

def serialized(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",",":"))

async def list_tools(ctx, params):
    return types.ListToolsResult(tools=[types.Tool.model_validate(t) for t in TOOLS.values()])

async def call_tool(ctx, params):
    try:
        value=await asyncio.to_thread(handle,params.name,params.arguments or {})
    except Failure as exc:
        value={"status":"error","error":{"code":exc.code,"message":str(exc)}}
    except (ValueError, TypeError, KeyError, OSError) as exc:
        value={"status":"error","error":{"code":"INVALID_ARGUMENT" if not isinstance(exc,OSError) else "IO_ERROR","message":str(exc)}}
    return types.CallToolResult(content=[types.TextContent(type="text",text=serialized(value))],
                                structuredContent=value,isError=value.get("status")=="error")

async def resources(ctx, params):
    return types.ListResourcesResult(resources=[
        types.Resource(uri="editor://sessions",name="运行中的离线编辑器",mimeType="application/json"),
        types.Resource(uri="editor://knowledge",name="本地知识库及版本",mimeType="application/json")])

async def templates(ctx, params):
    return types.ListResourceTemplatesResult(resourceTemplates=[types.ResourceTemplate.model_validate(t)
        for t in CONTRACT["listResourceTemplatesResult"]["resourceTemplates"]])

def read_uri(uri):
    u=urlsplit(uri); parts=[unquote(p) for p in u.path.split("/") if p]; query=parse_qs(u.query)
    if u.scheme!="editor":raise ValueError("未知 URI")
    if u.netloc=="blobs":
        return types.BlobResourceContents(uri=uri,mimeType="application/octet-stream",blob=encode(blob_path(uri).read_bytes()))
    if u.netloc=="knowledge":
        if not parts: data=handle("knowledge_sources",{})
        else:
            data=handle("knowledge_read",{"resource":uri})
            return types.TextResourceContents(uri=uri,mimeType="text/markdown",text=data["data"]["text"])
    elif u.netloc=="sessions" and not parts:data=handle("editor_sessions",{})
    elif u.netloc=="sessions" and len(parts)>=3:
        a={"session":parts[0]}
        if "rev" in query:a["revision"]=query["rev"][0]
        if parts[1]=="graphs" and len(parts)==4:
            data=handle("editor_graph_get",dict(**a,graph={"family":parts[2],"id":parts[3]}))
        elif parts[1]=="resources" and len(parts)==5:
            k=dict(zip(("domain","kind","subtype","id"),[query.get("domain",["0"])[0],*parts[2:]]))
            data=handle("editor_resource_get",dict(**a,key=k))
        elif parts[1]=="ops" and len(parts)==3:data=handle("editor_describe",{"session":parts[0],"operation":parts[2]})
        else:raise ValueError("未知编辑器资源")
    else:raise ValueError("未知编辑器资源")
    if data["status"]=="error":raise ValueError(data["error"]["message"])
    return types.TextResourceContents(uri=uri,mimeType="application/json",text=serialized(data))

async def read_resource(ctx, params):
    return types.ReadResourceResult(contents=[await asyncio.to_thread(read_uri,str(params.uri))])

server=Server("beyond-offline-editor",version=CONTRACT["contractVersion"],on_list_tools=list_tools,on_call_tool=call_tool,
              on_list_resources=resources,on_list_resource_templates=templates,on_read_resource=read_resource)

async def stdio():
    async with stdio_server() as (reader,writer):
        await server.run(reader,writer,server.create_initialization_options())

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--transport",choices=["stdio","http"],default="stdio")
    parser.add_argument("--port",type=int,default=8765)
    args=parser.parse_args()
    if args.transport=="stdio":asyncio.run(stdio())
    else:
        import uvicorn
        app=server.streamable_http_app(host="127.0.0.1",json_response=True)
        uvicorn.run(app,host="127.0.0.1",port=args.port,log_level="warning")
