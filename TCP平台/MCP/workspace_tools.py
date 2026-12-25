"""MCP operations for the resource manager, current project snapshots and WPF bridge."""
from collections import defaultdict
import os
from pathlib import Path
import tempfile

from editor_host import Failure, checked, digest, encode, num, only, pipe_call, values
import editor_content as content
import graph_export
import graph_index


ID = {"type": "string", "pattern": "^(0|[1-9][0-9]*)$"}
NAME = {"type": "string", "minLength": 1, "pattern": r"\S"}
PAGE = {"cursor": {"type": "string"}, "pageSize": {"type": "integer", "minimum": 1}}
GRAPH = {"family": ID, "id": ID}
BOOL = {"type": "boolean"}
SIZE = {"type": "number", "exclusiveMinimum": 0}
FOLDERS = {"folder.tree", "folder.get", "folder.search", "folder.contents", "folder.path"}
CANVAS_WRITES = {"graph.layout", "graph.undo", "graph.redo", "graph.save", "graph.comment.create",
                 "graph.comment.update", "graph.comment.delete"}
CANVAS_READS = {"graph.current", "graph.capture", "graph.introspect"}
BRIDGE = CANVAS_WRITES | CANVAS_READS | {"graph.comment.list", "ui.open", "ui.locate", "validation.open",
                          "validation.refresh", "validation.get", "validation.jump", "validation.close"}
HOST = {"backup.create", "backup.list", "backup.get", "backup.restore", "validation.run"}


def register(ops, output):
    def add(name, desc, props, required=(), *, write=False, binding="WPF", transactional=False):
        schema = {"type": "object", "properties": props, "additionalProperties": False, "required": list(required)}
        ops[name] = dict(operation=name, domain=name.split(".")[0], write=write, transactional=transactional,
                         description=desc, inputSchema=schema, outputSchema=output, binding=binding, available=True)
        return schema

    folder = {"category": ID, "id": ID}
    add("graph.families", "列出原生图族、分类、页号、资产类型和节点定义基族，编号使用十进制字符串。", {},
        binding="CN 7.3 WPF graph registry")
    add("graph.diagnostics", "核对关卡正文、资源快照与目录，列出缺失、重复、错配、名称为空及未知图族，不修改关卡。",
        dict(PAGE, family=ID, category=ID, id=ID, issue=NAME), binding="GIL 10.1 / 1010 / 1017")
    selector = dict(GRAPH, compound=BOOL, canvas=NAME)
    for name, desc, properties in [
        ("graph.current", "读取当前图、画布标识与选区。无参数取活动画布，也可指定 canvas 或 family 和 id。", selector),
        ("graph.capture", "读取未保存画布正文 nativeGraphBase64。指定新 PNG 文件 destination 时需要 requestId 和 expectedRevision。",
         dict(selector,destination=NAME)),
        ("graph.introspect", "读取可见画布的节点、位置、定义和实际引脚，支持 nodeIds 和 offset、limit 分页。",
         dict(selector,nodeIds={"type":"array","items":ID,"uniqueItems":True},offset={"type":"integer","minimum":0},
              limit={"type":"integer","minimum":1,"maximum":500})),
    ]:
        spec = add(name, desc, properties, binding="WPF canvas v3")
        spec["dependentRequired"] = {"family":["id"],"id":["family"],"compound":["family","id"]}
    ops["graph.capture"]["writesWhen"] = "destination"
    add("pin.list", "列出实际引脚和定义。items.index/slotIndex 为画布槽位。declaredIndex 为定义编号。canSetValue 与 valueHint 说明常量支持情况。",
        dict(GRAPH,nodeId=ID,view={"enum":["auto","live","saved"]}), ["family","id","nodeId"],binding="GIL 10.1 / node.f4")
    add("pin.add", "补建声明的引脚。kind 为 1 逻辑入、2 逻辑出、3 数据入、4 数据出。index 由定义决定，可能从 1 起或不连续，请查 pin.list。",
        dict(GRAPH,nodeId=ID,kind={"enum":[1,2,3,4]},index={"type":"integer","minimum":0,"maximum":4294967295}),
        ["family","id","nodeId","kind","index"],write=True,transactional=True,binding="GIL 10.1 / node.f4")
    types = {"enum":["float","string","int","bool"]}
    ops["node.instantiate"]["description"] = "按图族校验定义并构造原生引脚。需要绑定泛型时指定 valueType。"
    ops["node.instantiate"]["inputSchema"]["properties"]["valueType"] = types
    pin = ops["pin.set"]
    pin["description"] = "用 pinKeyBase64（实际键）或 index（定义编号，可加 kind=3）选数据输入引脚。写入 value 和可选 valueType，或提供完整 valueBase64。"
    for op in ("edge.link","edge.unlink"):
        ops[op]["description"] = "端点的 index 使用 pin.list 返回的画布槽位 slotIndex，定义序号可能与它不同。"
    schema = pin["inputSchema"]
    schema["properties"].update(kind={"const":3}, index={"type":"integer","minimum":0,"maximum":4294967295},
                                value={"type":["number","string","boolean"]}, valueType=types)
    schema["required"] = ["family","id","nodeId"]
    schema["allOf"] = [
        {"oneOf":[{"required":["pinKeyBase64"]},{"required":["index"]}]},
        {"oneOf":[{"required":["valueBase64"]},{"required":["value"]}]},
    ]
    schema["dependentRequired"] = {"kind":["index"],"valueType":["value"]}
    for name, description in {
        "get": "按分类和目录 ID 返回父目录、子目录、路径和资源条目。",
        "path": "从当前目录向上解析根路径，保留每级 ID。",
        "contents": "分页列出文件夹内的子目录、节点图、脚本及其他资源。recursive 可递归。",
        "search": "按名称、路径或编号搜索文件夹和资源，可限定 category。",
        "tree": "读取分类目录树，省略 category 返回各分类的根和未分类页签。"
    }.items():
        props = dict(folder)
        required = ["category", "id"]
        if name in ("contents", "search"):
            props.update(PAGE, query={"type": "string"}, recursive=BOOL)
        if name == "search":
            required = ["query"]
        if name == "tree":
            required = []
        schema = add("folder." + name, description, props, required, binding="1010 / 1017")
        if name in ("tree", "search"):
            schema["dependentRequired"] = {"id": ["category"]}
    ops["folder.move"]["inputSchema"]["required"] = ["category", "id", "parentId"]
    ops["folder.move"]["description"] = "移动整个目录，省略 name 保留原名；不能移至自身或后代。"
    ops["folder.delete"]["description"] = "移除目录及其子目录。资源保留并移至父目录或未分类页签。"
    for op in ("folder.create", "folder.rename", "folder.move"):
        ops[op]["inputSchema"]["properties"]["name"] = NAME
    add("folder.duplicate", "按原层级复制命名文件夹和其中的普通节点图或内联脚本，返回资源编号对照。",
        dict(folder, parentId=ID, name=NAME), ["category","id","parentId","name"],
        write=True, transactional=True, binding="1010 / GIL 6")
    add("script.move", "移动客户端脚本到脚本目录，保留文件映射。",
        {"id":ID,"folderId":ID}, ["id","folderId"], write=True, transactional=True, binding="1011 / 7900")
    duplicate = add("graph.duplicate", "复制普通节点图到指定目录并分配新编号。可直接使用源图 family、id。",
                    dict(GRAPH, name={**NAME, "maxLength": 30}, folderId=ID, recordBase64=NAME),
                    ["name", "folderId"], write=True, transactional=True, binding="WPF SaveAs / GIL 10.1")
    duplicate["anyOf"] = [{"required": ["family", "id"]}, {"required": ["recordBase64"]}]
    duplicate["dependentRequired"] = {"family": ["id"], "id": ["family"]}
    add("graph.move", "按图族选择分类和页，把图移至同类目标文件夹。正文存在且缺失目录引用时可补挂，建议先预演。",
        dict(GRAPH, folderId=ID), ["family","id","folderId"], write=True, transactional=True, binding="1011")
    add("graph.export", "导出当前保存的图到 JSON/GIA，或由 WPF 渲染完整画布 PNG。目标须是新文件的绝对路径。",
        dict(GRAPH, destination=NAME), ["family","id","destination"], write=True, binding="graph_export / WPF")
    for name, description, props, required in [
        ("list", "分页列出当前关卡的手动、事务和自动备份。", PAGE, []),
        ("get", "查看备份版本、关联文件和哈希。", {"id": NAME}, ["id"]),
        ("create", "备份当前 GIL、注释 JSON、日志配置和 external_lua_file。", {"label": NAME}, []),
        ("restore", "按备份 ID 还原。preview=true 仅核验；提交前自动保存当前版本，旧式 .bak 只还原 GIL。",
         {"id": NAME, "preview": BOOL}, ["id"])
    ]:
        add("backup." + name, description, props, required, write=name in ("create", "restore"), binding="LevelEdits / TCP平台备份")
    opened = add("ui.open", "按图族与 ID 打开图，或通过 resource 打开编辑器工具窗口。",
                 dict(GRAPH, compound=BOOL, resource={"enum": ["signals", "validation", "serverGraphs",
                      "clientGraphs", "clientScripts", "nodeManager", "loadMonitor", "logs"]}), write=True)
    opened["oneOf"] = [{"required": ["family","id"]}, {"required": ["resource"]}]
    add("ui.locate", "打开节点图，定位并选中指定存档节点。", dict(GRAPH, nodeId=ID, compound=BOOL),
        ["family","id","nodeId"], write=True)
    page = {"category": {"enum": ["playtest","risk"]}, "offset": {"type":"integer","minimum":0},
            "limit": {"type":"integer","minimum":1}}
    add("validation.run", "读取已保存关卡和当前离线保存回执，无需窗口。当前画布风险请用 validation.refresh。",
        page, binding="NativeSession / ContentValidation")
    for name, description in [("open","打开内容校验并读取本轮结果。"), ("refresh","重新运行校验，合并实际 WPF 图模型风险。"),
                              ("get","分页读取当前内容校验结果。"), ("close","关闭校验面板，返回编辑器。")]:
        add("validation." + name, description, {} if name=="close" else page, write=name!="get")
    add("validation.jump", "按校验结果的 family、id 跳转，可附带 nodeId。", dict(GRAPH, nodeId=ID),
        ["family","id"], write=True)
    add("graph.layout", "调用编辑器整理当前图。省略 nodeIds 整理全图，指定非空节点集合可局部整理。",
        dict(GRAPH, nodeIds={"type":"array","items":ID,"uniqueItems":True,"minItems":1}), GRAPH, write=True)
    for op, desc in [("undo","撤回图内上一项操作。"),("redo","重做图内刚撤回的操作。")]:
        add("graph." + op, desc, GRAPH, GRAPH, write=True)
    run = {"type":"object", "additionalProperties":False, "properties":{
        **{key:{"type":"string"} for key in ("text","family","color","highlight","href","label","imageData","videoPath","align")},
        **{key:BOOL for key in ("bold","italic","underline","strike")},
        **{key:SIZE for key in ("size","imageWidth","imageHeight")}}}
    edit = dict(GRAPH, text={"type":"string"}, runs={"type":"array","items":run}, width=SIZE, height=SIZE)
    add("graph.comment.list", "读取自由注释和节点注释、富文本片段及尺寸。", GRAPH, GRAPH)
    add("graph.comment.create", "在指定节点或画布坐标新增注释。通过 text 或 runs 设置内容。",
        dict(edit, nodeId=ID, x={"type":"number"}, y={"type":"number"}), GRAPH, write=True)
    add("graph.comment.update", "按 commentId 修改文字、富文本或尺寸。传入列表的 version 作为 expectedCommentVersion 可避免覆盖新编辑。", dict(edit,commentId=NAME,expectedCommentVersion=NAME),
        ["family","id","commentId"], write=True)
    add("graph.comment.delete", "删除指定注释，可用 expectedCommentVersion 检查目标未被改动。", dict(GRAPH,commentId=NAME,expectedCommentVersion=NAME), ["family","id","commentId"], write=True)
    add("graph.save", "请求 WPF 保存目标画布。使用最新修订及重开回读核实落盘。", dict(GRAPH), GRAPH, write=True)
    for op in CANVAS_WRITES | {"graph.export", "graph.comment.list", "validation.jump"}:
        spec = ops[op]["inputSchema"]
        spec["properties"] = dict(spec["properties"], compound=BOOL)
        if op in CANVAS_WRITES:
            spec["properties"]["expectedCanvasSha256"]={"type":"string","pattern":"^[0-9a-fA-F]{64}$"}
        if op in CANVAS_WRITES and op!="graph.save":
            spec["properties"]["save"] = {"type":"boolean", "default":False}


def pins(view, args):
    _, graph = view.graph(args["family"], args["id"])
    node = next((n for n in values(only(graph,1),3) if str(num(n,1))==args["nodeId"]),None)
    if node is None:
        raise Failure("NOT_FOUND","当前图中没有此节点")
    def port(key):
        return {"kind":num(key,1),"index":num(key,2),"pinKeyBase64":encode(key)}
    rows=[]
    for raw in values(node,4):
        links=[{"nodeId":str(num(link,1)),**port(only(link,2))} for link in values(raw,5)]
        rows.append({**port(only(raw,1)),"links":links,"type":str(num(raw,4)),"recordBase64":encode(raw)})
    return {"items":rows,"total":len(rows)}


def directory_view(view, op, args, paged):
    by_id = {}
    children = defaultdict(list)
    for folder in view.folders:
        key = (folder["category"], folder["id"])
        if key in by_id:
            raise Failure("AMBIGUOUS_FOLDER", "分类内文件夹编号重复：" + "/".join(key))
        by_id[key] = folder
        children[folder["category"], folder["parentId"]].append(key)
    category = args.get("category")
    if "id" in args:
        start = [(category,args["id"])]
        if start[0] not in by_id:
            raise Failure("NOT_FOUND","当前分类中没有该文件夹")
    else:
        start = [k for k,f in by_id.items() if f["parentId"] is None and category in (None, k[0])]

    def path(key):
        result = []
        while key in by_id:
            item = by_id[key]
            result.append({"name":item["name"],"id":key[1]})
            key = key[0],item["parentId"]
            if len(result) > len(by_id):
                raise Failure("INVALID_FOLDER", "文件夹层级成环")
        return result[::-1]

    def graph_item(folder, entry):
        return graph_index.describe_entry(view, folder, entry)

    def describe(key, recursive):
        f = by_id[key]
        return {**f,"path":path(key),"type":"folder",
                "entries":[graph_item(f,e) for e in f["entries"]],
                "children":[describe(child,True) if recursive else by_id[child]["id"] for child in children[key]]}

    if op=="folder.path":
        return {"category":category,"path":path(start[0])}
    if op=="folder.get":
        return describe(start[0],False)
    if op=="folder.tree":
        return {"roots":[describe(k,True) for k in start]}
    query = args.get("query","").casefold()
    result = []
    pending = list(reversed(start))
    while pending:
        key = pending.pop()
        f = by_id[key]
        current = path(key)
        candidates = [graph_item(f,e) for e in f["entries"]]
        if op=="folder.search" and key in start:
            candidates.append({k:f[k] for k in ("id","name","category","parentId")} | {"type":"folder"})
        for child in children[key]:
            candidates.append({k:by_id[child][k] for k in ("id","name","category","parentId")} | {"type":"folder"})
        for item in candidates:
            route = path((item["category"],item["id"])) if item["type"]=="folder" else current
            if query in "/".join([*(v["name"] for v in route),item.get("name",""),item["id"]]).casefold():
                result.append({**item,"path":route})
        if args.get("recursive", op=="folder.search"):
            pending.extend(reversed(children[key]))
    return paged(result, args, view.revision)


def export_file(view, args):
    dest = Path(args["destination"])
    extension = dest.suffix.lower()
    if not dest.is_absolute() or extension not in (".json",".gia") or dest.name.lower().endswith(".gil.comments.json"):
        raise Failure("INVALID_ARGUMENT","请选择 JSON 或 GIA 新文件的绝对路径")
    graph_id = args["id"]
    if args.get("compound"):
        from compound_tools import read
        descriptor = read(view,"compound.get",{"id":graph_id})
        if descriptor["family"] != args["family"]:
            raise Failure("INVALID_ARGUMENT","复合定义不属于该图族")
        graph_id = descriptor["implementationId"]
    _, row = view.graph(args["family"], graph_id)
    info = checked(pipe_call(view.session, "info", expectedRevision=view.revision))
    level = Path(info["data"]["levelPath"])
    if dest.exists():
        raise Failure("ALREADY_EXISTS","导出目标已经存在")
    dest.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=dest.parent) as folder:
        temp = Path(folder)/dest.name
        graph_export.export(level, only(row,1), extension[1:], temp, dest.name)
        if digest(level.read_bytes()) != view.revision:
            raise Failure("REVISION_CONFLICT","导出期间存档已有更新")
        os.rename(temp, dest)
    return {"path":str(dest),"sha256":digest(dest.read_bytes()),"size":dest.stat().st_size}
