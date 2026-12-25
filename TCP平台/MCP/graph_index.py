"""Join native graph headers to folder leaves. Never infer a family from a node key."""
from collections import Counter, defaultdict

from archive import GRAPH_REGISTRY, only
from editor_host import graph_name, num

NAMES = {
    20000: "实体节点图", 20001: "布尔过滤器节点图", 20002: "角色技能节点图",
    20003: "状态节点图", 20004: "职业节点图", 20005: "道具节点图",
    20006: "整数过滤器节点图", 20007: "造物状态决策节点图", 20008: "造物技能节点图",
    20009: "造物状态节点图", 20010: "角色操控技能节点图",
}
BY_PAGE = {str(page): str(f) for f, (_, page, _, _) in GRAPH_REGISTRY.items()}
BY_CATEGORY = {str(category): str(f) for f, (category, _, _, _) in GRAPH_REGISTRY.items()}


def registry():
    return [dict(family=str(f), name=NAMES[f], category=str(c), page=str(p), giaCategory=g,
                 nodeBase=str(b), side="server" if b == 20000 else "client",
                 registeredInMode1=f not in (20002,20004,20010))
            for f, (c,p,g,b) in GRAPH_REGISTRY.items()]


def ordinary(record):
    return num(only(only(record, 1), 1), 3) != 21002


def describe_entry(view, folder, entry):
    row = dict(entry, folderId=folder["id"], category=folder["category"], type="resource")
    family = BY_PAGE.get(entry["page"])
    if hasattr(view,"live_names"):
        if family:
            row["family"]=family
            name=view.live_names.get((family,entry["id"]))
            if name is not None:row.update(type="graph",name=name)
            else:row["issue"]="NOT_IN_LIVE_REGISTRY"
        elif entry["page"]=="7900":row["type"]="script"
        return row
    if family:
        row["family"] = family
        graph = view.graphs.get((family, entry["id"]))
        if BY_CATEGORY.get(folder["category"]) != family:
            row["issue"] = "CATEGORY_MISMATCH"
        if graph and ordinary(graph[1]):
            name = graph_name(graph[1])
            row.update(type="graph", name=name)
            if not name.strip():
                row.setdefault("issue", "EMPTY_NAME")
        else:
            row.setdefault("issue", "MISSING_DOCUMENT")
    elif entry["page"] == "7900":
        key = ("0", "30", "0", entry["id"])
        row.update(type="script", name=view.names.get(key, ""))
        if folder["category"] != "69":
            row["issue"] = "CATEGORY_MISMATCH"
        elif key not in view.documents:
            row["issue"] = "MISSING_DOCUMENT"
        elif not row["name"].strip():
            row["issue"] = "EMPTY_NAME"
    return row


def diagnostics(view, inventory, args, paged):
    # GIL 10.4 contains compound implementations. They do not have independent directory leaves.
    identities = defaultdict(list)
    by_id = defaultdict(set)
    for record in inventory:
        if record["slot"] != 1 or record["kind"] == "21002":
            continue
        key = record["family"], record["id"]
        identities[key].append(record)
        by_id[key[1]].add(key[0])
    issues, linked, scripts = [], defaultdict(list), defaultdict(list)
    categories = {f["category"] for f in view.folders}
    for folder in view.folders:
        for leaf in folder["entries"]:
            row = describe_entry(view, folder, leaf)
            family = row.get("family")
            if family:
                key = family, row["id"]
                server = GRAPH_REGISTRY[int(family)][3] == 20000
                candidates = sorted(f for f in by_id[row["id"]] if int(f) in GRAPH_REGISTRY
                                    and (GRAPH_REGISTRY[int(f)][3] == 20000) == server)
                if row.get("issue") == "MISSING_DOCUMENT" and candidates:
                    row["issue"] = "FAMILY_MISMATCH" if family not in candidates else "UNPUBLISHED"
                    row["candidateFamilies"] = candidates
                if row.get("issue") != "CATEGORY_MISMATCH" and key in identities:
                    linked[key].append(row)
            elif row["type"] == "script" and folder["category"] == "69":
                scripts[row["id"]].append(row["folderId"])
            if "issue" in row:
                issues.append(row)
    for (family, rid), records in identities.items():
        item = dict(family=family, id=rid, name=records[0]["name"], type="graph")
        binding = GRAPH_REGISTRY.get(int(family))
        if not binding:
            issues.append(dict(item, issue="UNKNOWN_FAMILY"))
            continue
        cat, page = map(str, binding[:2])
        item.update(category=cat, page=page)
        refs = linked[family, rid]
        if len(records) > 1:
            issues.append(dict(item, issue="DUPLICATE_DOCUMENT", count=len(records)))
        if len(refs) > 1:
            issues.append(dict(item, issue="DUPLICATE_REFERENCE", folderIds=[r["folderId"] for r in refs]))
        elif not refs:
            issues.append(dict(item, issue="MISSING_REFERENCE", categoryPresent=cat in categories))
    for key in view.documents:
        if key[1:3] != ("30", "0"):
            continue
        item = dict(type="script",category="69",page="7900",id=key[3],name=view.names.get(key,""))
        folders = scripts[key[3]]
        if not folders:
            issues.append(dict(item,issue="MISSING_REFERENCE",categoryPresent="69" in categories))
        elif len(folders)>1:
            issues.append(dict(item,issue="DUPLICATE_REFERENCE",folderIds=folders))
    visible = [r for r in issues if all(r.get(k) == args[k] for k in ("family","category","id","issue") if k in args)]
    result = paged(visible, args, view.revision)
    result.update(counts=dict(Counter(r["issue"] for r in visible)), graphs=sum(map(len, identities.values())),
                  scope="ordinary graphs and client scripts")
    return result
