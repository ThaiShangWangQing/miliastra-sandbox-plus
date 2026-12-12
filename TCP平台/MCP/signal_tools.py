"""Named signal operations. The host owns definition generation, ID allocation and atomic edits."""
from editor_host import Failure, num, only, readable, values


ROLES = {1: "sender", 2: "listener", 7: "client", 9: "script"}
TYPES = {
    1: "entity", 2: "guid", 3: "int", 4: "bool", 5: "float", 6: "string",
    7: "guidList", 8: "intList", 9: "boolList", 10: "floatList", 11: "stringList",
    12: "vector3", 13: "entityList", 15: "vector3List", 20: "config", 21: "prefab",
    22: "configList", 23: "prefabList",
}


def register(ops, operation, types):
    name = {"type": "string", "minLength": 1}
    parameters = {"type": "array", "maxItems": 10, "items": {
        "type": "object", "additionalProperties": False, "required": ["name", "type"],
        "properties": {"name": name, "type": {"enum": [*TYPES, *map(str, TYPES), *TYPES.values()]}}}}
    specs = {
        "get": ("name", "读取命名信号的参数、当前修订及各角色节点定义键。"),
        "references": ("name", "按角色定义键枚举本关普通图、复合图中的信号节点。"),
        "create": ("name", "创建命名信号及四种角色定义，parameters 可省略。"),
        "edit": ("name parameters", "按顺序替换完整参数表，可同时指定 newName。已引用的信号仅支持兼容更新。"),
        "rename": ("name newName", "改名并同步本关图内的信号选择引脚，保留角色节点和连线。"),
        "delete": ("name", "删除未被节点图引用的信号及其角色定义。"),
        "place": ("name role family id nodeId position", "在指定图中放置带正确引脚编号和信号名的角色节点。"),
    }
    for action, (keys, description) in specs.items():
        op = "signal." + action
        operation(op, "name", "WPF Signal / GIL 10.5 + 10.2", action not in ("get", "references"))
        entry = ops[op]
        entry["description"] = description
        schema = entry["inputSchema"]
        schema["required"] = keys.split()
        props = {"name": name}
        if action in ("create", "edit"):
            props["parameters"] = parameters
        if action in ("edit", "rename"):
            props["newName"] = name
        if action == "place":
            props["role"] = {"enum": list(ROLES.values())}
            props.update({key: types[key] for key in ("family", "id", "nodeId", "position")})
        schema["properties"] = props


def _identity(key):
    return tuple(num(key, field) for field in range(1, 6))


def read(view, operation, arguments):
    doc = view.documents.get(("0", "300", "1", "1073741825"))
    entries = values(only(only(doc, 24), 1), 3) if doc else []
    matches = [row for row in entries if readable(only(row, 3)) == arguments["name"]]
    if not matches:
        raise Failure("NOT_FOUND", "本关没有此信号")
    if len(matches) != 1:
        raise Failure("AMBIGUOUS_SIGNAL", "本关有重复信号名")
    row = matches[0]
    roles = {_identity(only(row, slot)): role for slot, role in ROLES.items() if values(row, slot)}
    # Some 7.1 saves have a script definition referenced by the sender, but no f9 in the registration.
    if not values(row, 9):
        key = ("0", "23", "0", str(num(only(row, 1), 5)))
        for wrapper in values(view.documents.get(key, b""), 21):
            for definition in values(wrapper, 1):
                for metadata in values(only(definition, 1), 107):
                    for payload in values(metadata, 101):
                        for script in values(payload, 4):
                            if ("0", "23", "0", str(num(script, 5))) in view.documents:
                                roles[_identity(script)] = "script"
    result = {"name": arguments["name"], "revision": str(num(row, 6)),
              "parameters": [{"name": readable(only(p, 1)), "type": str(num(p, 2)),
                              "typeName": TYPES.get(num(p, 2))} for p in values(row, 4)],
              "roles": {role: dict(zip(("domain", "family", "type", "variant", "id"), map(str, k)))
                        for k, role in roles.items()}}
    if operation == "signal.references":
        refs = []
        for (family, graph_id), (_, record) in view.graphs.items():
            graph = only(record, 1)
            for node in values(graph, 3):
                role = roles.get(_identity(only(node, 2)))
                if role:
                    refs.append({"family": family, "id": graph_id, "graphName": readable(next(iter(values(graph, 2)), b"")),
                                 "nodeId": str(num(node, 1)), "role": role})
        result.update(references=refs, total=len(refs))
    return result
