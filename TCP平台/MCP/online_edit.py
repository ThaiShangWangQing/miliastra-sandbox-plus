"""Project one canvas edit in memory and commit only to its original WPF tab."""
from copy import deepcopy
from editor_host import Failure, decoded, digest
from editor_tools import validate
import online_read as read

CANVAS = set("""node.add node.instantiate node.replace node.remove pin.add pin.set pin.reset
edge.link edge.unlink edge.connect edge.disconnect variable.add variable.replace variable.remove
graph.replace graph.properties.set signal.place""".split())
BATCH = CANVAS | {"node.move"}
DIRECTORY = set("""graph.create graph.rename graph.delete graph.move graph.duplicate folder.create folder.rename
folder.move folder.delete folder.duplicate resource.move script.move""".split())
DEFS = {"signal.create","signal.rename","signal.delete","signal.edit",
        "compound.create","compound.edit","compound.delete","compound.extract"}
SCRIPTS={"script.create","script.rename","script.delete","script.path","script.reload","script.write","debug.watch.set"}
NATIVE = DIRECTORY | DEFS | SCRIPTS | {"asset.import.open"}
DESCRIPTIONS={
    "asset.import.open":"按 asset.catalog 的包名与摘要核对 WPF 原生资产索引。默认预览，preview=false 和 index 打开原生导入窗口，由用户确认。",
    "backup.create":"备份当前已保存的 GIL、注释、日志设置和外部 Lua。expectedRevision 使用最近一次存档查询的 revision。",
    "graph.create":"按图族 family 和目录 folderId 创建普通节点图，核对返回的 observed 和 id。",
    "graph.rename":"通过原生资源管理器改名。先关闭目标图的编辑页。",
    "graph.delete":"删除未打开的普通图，必须提供 expectedName，可附加 expectedGraphSha256。",
    "graph.move":"将已登记的普通图移动至同分类的另一个目录。",
    "graph.replace":"替换当前普通图的完整记录，recordBase64 使用 graph.get 的 record 数据块，保留资源键。",
    "node.add":"用节点的 recordBase64 和匹配的 nodeId 添加到可见普通图。",
    "node.replace":"按 nodeId 替换节点原生记录，建议同时提供 expectedCanvasSha256。",
    "node.remove":"删除目标节点并清除指向它的图内连线。",
    "pin.reset":"按 pin.list 返回的 pinKeyBase64 重置引脚常量。",
    "edge.connect":"用节点、引脚键和原生 linkBase64 添加连线。按端点连接请用 edge.link。",
    "edge.disconnect":"按原生引脚键和原始连线记录断开连接。按端点断开请用 edge.unlink。",
    "variable.add":"向普通图添加原生变量记录，recordBase64 格式见 graph.get 的 variables。",
    "variable.replace":"替换指定变量记录，index 从零开始。",
    "variable.remove":"移除指定变量，index 从零开始。请事先核对引用。",
    "folder.create":"在图或脚本分类的指定父目录下新建目录。",
    "folder.rename":"修改自建目录名称。系统目录不能改名。",
    "folder.move":"移动自建目录，在同分类内保留原名。改名请另用 folder.rename。",
    "folder.delete":"删除空的自建目录，必须提供当前 expectedName。",
    "folder.duplicate":"逐项复制节点图目录及其普通图。仅支持图目录，返回 complete、partial 和 items。",
    "resource.move":"按 category、page、id 将图或脚本移动到同分类目录。",
    "script.create":"在客户端脚本目录创建未绑定文件的脚本。",
    "script.rename":"修改 WPF 中的脚本名称，保留文件绑定。",
    "script.delete":"删除 WPF 脚本资源，必须提供 expectedName。",
    "script.path":"绑定到当前关卡 external_lua_file 中已有的 Lua 文件，传空串取消绑定。",
    "script.write":"原子更新已绑定的外部 Lua，要求 script.get 的 expectedSourceSha256，保留备份，不执行或自动重载。",
    "compound.edit":"修改服务端复合节点名称和说明。暂不接受 pins。",
    "compound.delete":"删除未打开且未被调用的复合节点，必须传入 expectedName。",
    "signal.place":"按已保存的信号定义和 role 在可见画布上放置节点，需本机关卡匹配。"
}
OPTIONS = {"save":{"type":"boolean"},"preview":{"type":"boolean"},"expectedCanvasSha256":read.REV}
TEXT = {"type":"string","minLength":1}
def edit_schema(op):
    if op=="asset.import.open":
        return read.schema(dict(package=TEXT,catalogRevision=read.REV,sha256=read.REV,preview={"type":"boolean"},
            index={"type":"integer","minimum":0,"maximum":4294967295}),["package","catalogRevision","sha256"])
    if op=="script.write":
        return read.schema(dict(id=read.ID,source={"type":"string","maxLength":4194304},
            expectedSourceSha256=read.REV,expectedPath={"type":"string"},expectedName=TEXT),
            ["id","source","expectedSourceSha256"])
    if op=="script.reload":return read.schema(dict(id=read.ID,expectedName=TEXT,expectedPath={"type":"string"}),["id"])
    spec=deepcopy(read.OPS[op]["inputSchema"])
    props=spec["properties"]
    if op in ("compound.edit","compound.delete"):
        props["expectedName"]=TEXT
        if op=="compound.delete":spec["required"].append("expectedName")
        else:
            props.pop("pins",None)
            spec["anyOf"]=[{"required":["name"]},{"required":["description"]}]
    if op=="compound.extract":props["expectedCanvasSha256"]=read.REV
    if op=="graph.duplicate":
        return read.schema({k:props[k] for k in ("family","id","name","folderId")} |
                           {"expectedName":TEXT,"expectedFolderId":read.ID,"expectedGraphSha256":read.REV},
                           ["family","id","name","folderId"])
    if op in DIRECTORY and not op.endswith(".create"):
        props.update(expectedName=TEXT,expectedFolderId=read.ID)
        if op.startswith("graph."):props["expectedGraphSha256"]=read.REV
        if op.endswith(".delete"):spec["required"].append("expectedName")
    if op in ("script.delete","script.rename","script.path"):
        props["expectedName"]=TEXT
        if op=="script.delete":spec["required"].append("expectedName")
        if op=="script.path":props["expectedPath"]={"type":"string"}
    if op in CANVAS:
        props.update(OPTIONS)
        if op=="node.instantiate":
            props["position"]=deepcopy(read.OPS["node.move"]["inputSchema"]["properties"]["position"])
    return spec

SCHEMAS={op:edit_schema(op) for op in CANVAS | NATIVE}
SCHEMAS["backup.create"]=read.schema({"label":{"type":"string","maxLength":120},"expectedRevision":read.REV},["expectedRevision"])
BATCH_SCHEMA=read.schema(dict(family=read.ID,id=read.ID,**OPTIONS,
    changes={"type":"array","minItems":1,"maxItems":256,"items":read.schema({
        "operation":{"enum":sorted(BATCH)},"arguments":{"type":"object"}},["operation","arguments"])}),
    ["family","id","changes"])

def steps(batch):
    validate(BATCH_SCHEMA,batch)
    if batch.get("preview") and batch.get("save"):
        raise Failure("INVALID_ARGUMENT","预演不能同时提交保存")
    result=[]
    for entry in batch["changes"]:
        op=entry["operation"]
        a=dict(entry["arguments"])
        if set(a) & (set(OPTIONS)|{"family","id"}):
            raise Failure("INVALID_ARGUMENT","目标图、预演、修订和保存参数仅能出现在批次外层")
        a.update(family=batch["family"],id=batch["id"])
        validate(SCHEMAS[op] if op in CANVAS else read.OPS[op]["inputSchema"],a)
        pos=a.pop("position",None) if op=="node.instantiate" else None
        result.append(dict(operation=op,arguments=a))
        if pos is not None:
            result.append(dict(operation="node.move",arguments={k:a[k] for k in ("family","id","nodeId")}|dict(position=pos)))
    if len(result)>256:raise Failure("INVALID_ARGUMENT","含附带移动在内最多 256 步")
    return result

def change(call,pid,session,op,params):
    if op=="backup.create":
        validate(SCHEMAS[op],params)
        ctx=read.Query(call,pid,session,params["expectedRevision"])
        return ctx.saved(op,label=params.get("label","在线 MCP"))["data"]
    if op in NATIVE:
        validate(SCHEMAS[op],params)
        return call(pid,op,session,params)
    if op=="graph.edit":
        batch=dict(params)
    else:
        validate(SCHEMAS[op],params)
        args=dict(params)
        batch={k:args.pop(k) for k in ("family","id",*OPTIONS) if k in args}
        batch["changes"]=[dict(operation=op,arguments=args)]
    changes=steps(batch)
    target={k:batch[k] for k in ("family","id")}
    ctx=read.Query(call,pid,session)
    visible=ctx.call("graph.capture",target)
    sha=visible["sha256"]
    raw=visible["nativeGraphBase64"]
    if (visible["family"],visible["id"])!=(target["family"],target["id"]) or visible.get("compound") or digest(decoded(raw))!=sha:
        raise Failure("GRAPH_MISMATCH","当前画布与目标不符")
    if batch.get("expectedCanvasSha256",sha).lower()!=sha:
        raise Failure("EDIT_CONFLICT","画布内容已变化，请重新读取")
    request=dict(nativeGraphBase64=raw,changes=changes)
    # A normal edit uses only the current graph. Signal placement and custom
    # node definitions also need the matching level's definition tables.
    from archive import only,values
    def custom(key):
        return 22001 in values(key,3)
    needs_level=any(s["operation"]=="signal.place" or
                    (s["operation"]=="node.instantiate" and custom(decoded(s["arguments"]["definitionKeyBase64"])))
                    for s in changes)
    has_custom=any(custom(only(n,2)) for n in values(decoded(raw),3))
    if needs_level or (has_custom and ctx.info.get("savedLevelAvailable")):
        projected=ctx.saved("graph.project",**request)["data"]
    else:
        projected=ctx.run_reader(dict(action="graph.project",session=session,**request))["data"]
    if read.identity(ctx.call("session.check"))!=read.identity(ctx.info):
        raise Failure("SESSION_MISMATCH","会话已切换，未提交")
    response=ctx.call("canvas.project",dict(**target,canvas=visible["canvas"],expectedCanvasSha256=sha,
        preview=batch.get("preview",False),save=batch.get("save",False),nativeGraphBase64=projected["nativeGraphBase64"]))
    response["results"]=projected["results"]
    return response
