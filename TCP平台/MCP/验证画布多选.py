"""Verify a real, open graph on a test copy, using independent MCP clients."""
import argparse
import asyncio
import hashlib
import json
from pathlib import Path
import sys
import uuid
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

async def verify(level):
    params=StdioServerParameters(command=sys.executable,args=["-B","-X","utf8",str(Path(__file__).with_name("server.py"))])
    digest=hashlib.sha256(level.read_bytes()).hexdigest()
    async with Client(params,mode="legacy") as writer, Client(params,mode="2026-07-28") as reader:
        async def call(client,tool,args):
            reply=await client.call_tool(tool,args)
            if reply.is_error:raise ValueError(reply.structured_content)
            return reply.structured_content
        discovery=await call(reader,"editor_sessions",{})
        sid,=[s["instance"] for s in discovery["data"]["sessions"] if Path(s["levelPath"])==level]
        async def get():
            return (await call(reader,"editor_invoke",dict(session=sid,operation="ui.canvas.get",arguments={})))["data"]["canvases"]
        canvas,=await get()
        token=canvas["canvas"]
        nodes=canvas["nodes"]
        assert len(nodes)>=3
        async def set_selected(ids):
            args=dict(session=sid,operation="ui.canvas.select",arguments={"canvas":token,"nodeIds":ids},
                      expectedRevision=digest,requestId=uuid.uuid4().hex)
            result=await call(writer,"editor_invoke",args)
            observed,=await get()
            assert observed["canvas"]==token and set(observed["selected"])==set(ids) and result["revision"]==digest
            return observed["selected"]
        try:
            subset=await set_selected([nodes[0],nodes[2],nodes[-1]])
            request=dict(session=sid,operation="ui.canvas.select",arguments={"canvas":token,"nodeIds":[nodes[1],"4294967295"]},
                         expectedRevision=digest,requestId=uuid.uuid4().hex)
            invalid=await writer.call_tool("editor_invoke",request)
            assert invalid.is_error and (await get())[0]["selected"]==subset
            many=await set_selected(nodes)
            none=await set_selected([])
            return dict(graph=canvas["name"],resource=canvas["resource"],allNodes=nodes,subset=subset,
                        selectAll=many,clear=none,invalidChangePreserved=True,sha256=digest)
        finally:
            await set_selected(canvas["selected"])
            assert hashlib.sha256(level.read_bytes()).hexdigest()==digest

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level",type=Path)
    parser.add_argument("--report",type=Path)
    args=parser.parse_args()
    output=json.dumps(asyncio.run(verify(args.level.resolve())),ensure_ascii=False,indent=2)
    print(output)
    if args.report:args.report.write_text(output+"\n","utf8")
