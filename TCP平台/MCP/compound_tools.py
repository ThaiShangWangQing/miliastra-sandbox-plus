"""Compound node documents and WPF graph settings for the 7.2 offline editor."""
import struct

from editor_host import Failure, encode, fields, num, only, readable, values

READS = {"compound.list", "compound.get", "compound.references", "graph.properties.get"}
ID = {"type": "string", "pattern": "^(0|[1-9][0-9]*)$"}
NAME = {"type": "string", "minLength": 1, "maxLength": 30}
TEXT = {"type": "string"}
GRAPH = {"family": ID, "id": ID}


def schema(properties, required=None):
    return {"type": "object", "properties": properties,
            "required": list(properties) if required is None else required, "additionalProperties": False}


def register(ops, invoke_schema):
    target = schema({"nodeId": ID, "index": {"type": "integer", "minimum": 0, "maximum": 2147483647}})
    pin = schema({"kind": {"enum": [1, 2, 3, 4]}, "name": TEXT, "typeBase64": TEXT,
                  "version": {"type": "integer", "minimum": 0, "maximum": 4294967295},
                  "index": {"type": "integer", "minimum": 0},
                  "targets": {"type": "array", "items": target, "minItems": 1}},
                 ["kind", "targets"])
    basic = {"name": NAME, "description": TEXT}
    definitions = {
        "compound.list": (schema({}), "列出复合节点的定义 ID、实现图 ID 和名称。"),
        "compound.get": (schema({"id": ID}), "按定义 ID 读取名称、说明、完整定义键、引脚与图内对应端点。"),
        "compound.references": (schema({"id": ID}), "列出普通图和复合图中引用此定义的节点。"),
        "compound.create": (schema(basic, ["name"]), "建立独立的服务器复合图和节点定义，返回定义和实现两个编号。"),
        "compound.edit": (schema({"id": ID, **basic, "pins": {"type": "array", "items": pin}}, ["id"]),
                          "修改名称、说明或完整虚拟引脚表。同类按传入顺序编号，重排时保留 get 返回的 version 联动调用方。"),
        "compound.delete": (schema({"id": ID}), "删除无调用方的复合节点及其专属实现图。"),
        "compound.bind": (schema({"id": ID, "implementationId": ID, "swap": {"type": "boolean"}},
                                 ["id", "implementationId"]),
                          "绑定接口兼容的服务器复合图。目标已有定义时需显式 swap=true 同步交换。"),
        "compound.extract": (schema({**GRAPH, **basic, "nodeIds": {"type": "array", "items": ID,
                              "minItems": 1, "uniqueItems": True}}, ["family", "id", "name", "nodeIds"]),
                             "将服务器图选定节点封装为复合节点，转接跨边界连线。"),
        "graph.properties.get": (schema(GRAPH), "读取图名、图类型、节点数和 WPF 过滤器执行间隔。"),
        "graph.properties.set": (schema({**GRAPH, "name": NAME, "filterInterval": {
            "type": "number", "minimum": 0.03, "maximum": 999999}}, ["family", "id"]),
            "设置普通图名称、客户端过滤器执行时间间隔（秒）。")
    }
    for op, (spec, description) in definitions.items():
        ops[op] = {"operation": op, "domain": op.split(".")[0], "description": description,
                   "write": op not in READS, "transactional": op not in READS, "available": True,
                   "binding": "GIL 10.2 / 10.4" if op.startswith("compound.") else "GIL 10.1 / f2 / f101",
                   "inputSchema": spec, "outputSchema": invoke_schema}


def first_text(message, field):
    return readable(next(iter(values(message, field)), b""))


def entries(view):
    for key, doc in view.documents.items():
        if key[1:3] != ("23", "0"):
            continue
        data = only(only(only(doc, 21), 1), 1)
        if not any(num(m, 1) == 1000 for m in values(data, 107)):
            continue
        header = only(data, 4)
        impl = only(header, 4)
        if num(impl, 3) != 21002:
            continue
        yield {"id": key[3], "name": first_text(data, 200), "description": first_text(data, 201),
               "definitionKeyBase64": encode(only(header, 1)), "family": str(num(impl, 2)),
               "implementationId": str(num(impl, 5))}, data


def port(raw):
    return num(raw, 1), num(raw, 2)


def properties(graph, args):
    header = only(graph, 1)
    interval = next((struct.unpack("<f", v)[0] for tag, wire, v in fields(graph)
                     if tag == 101 and wire == 5), None)
    return {**args, "graphType": str(num(header, 3)), "name": first_text(graph, 2),
            "nodeCount": len(values(graph, 3)), "filterInterval": interval,
            "supportsFilterInterval": args["family"] in {"20001", "20006"}}


def read(view, op, args):
    if op == "graph.properties.get":
        _, record = view.graph(args["family"], args["id"])
        return properties(only(record,1),args)
    if op == "compound.list":
        return {"compounds": [row for row, _ in entries(view)]}
    found = next(((r, body) for r, body in entries(view) if r["id"] == args["id"]), None)
    if found is None:
        raise Failure("NOT_FOUND", "找不到该复合节点定义")
    row, data = found
    if op == "compound.references":
        definition = only(only(data, 4), 1)
        identity = tuple(num(definition, f) for f in range(1, 6))
        callers = []
        for (family, gid), (_, record) in view.graphs.items():
            graph = only(record, 1)
            for node in values(graph, 3):
                if any(tuple(num(key, f) for f in range(1, 6)) == identity
                       for tag in (2, 3) for key in values(node, tag)):
                    callers.append({"family": family, "id": gid, "name": first_text(graph, 2),
                                    "nodeId": str(num(node, 1))})
        return {**row, "callers": callers}
    _, record = view.graph(row["family"], row["implementationId"])
    graph = only(record, 1)
    targets = {}
    for binding in values(graph, 4):
        targets.setdefault(port(only(binding, 1)), []).append({
            "nodeId": str(num(binding, 2)), "index": num(only(binding, 3), 2)})
    pins = []
    for kind in range(1, 5):
        for raw in values(data, 99 + kind):
            key = port(only(raw, 3))
            pins.append({"kind": kind, "index": key[1], "name": first_text(raw, 1),
                         "version": num(raw, 8), "targets": targets.get(key, []),
                         "typeBase64": encode(next(iter(values(raw, 4)), b""))})
    return {**row, "nodeCount": len(values(graph, 3)), "pins": pins}
