"""7.2 WPF graph keys in 3006 records and the graph watch lists in 3001/3003."""
import hashlib
import json
import time
from pathlib import Path

from archive import message, only, values, varint
from editor_host import Failure, num, encode
import editor_content as content


def graph_id(view, graph):
    family, id_text = graph["family"], graph["id"]
    view.graph(family, id_text)
    if sum(gid == id_text for _, gid in view.graphs) != 1:
        raise Failure("AMBIGUOUS_GRAPH", "此日志格式只保存图编号，当前关卡有同号图")
    return int(id_text)


def matching_rows(record, wanted, query, filename):
    rows = []
    for row in values(record, 1):
        # f7 is the graph key. f10 has a similar layout but identifies the owner.
        graph = next(iter(values(row, 7)), b"")
        if num(graph, 1) != 1 or num(graph, 2) != wanted:
            continue
        if query and query.casefold() not in filename.casefold() and query.encode() not in row:
            continue
        rows.append(row)
    return rows


def watch_lists(request):
    settings = only(request, 1)
    watches = {name: [{"type": str(num(k, 1)), "id": str(num(k, 2))} for k in values(settings, tag)]
               for name, tag in (("server", 3), ("client", 4))}
    return dict(watches,enabled=bool(num(settings,2)),includeClientScripts=bool(num(settings,5)))


def trace_page(record, start, limit):
    items = []
    total = 0
    for row_index, row in enumerate(values(record, 1)):
        for payload in values(row, 21):
            for step_index, step in enumerate(values(payload, 1)):
                if start <= total < start + limit:
                    path = []
                    for value in values(step, 1):
                        if isinstance(value, int):
                            path.append(value)
                        else:
                            pos = 0
                            while pos < len(value):
                                node, pos = varint(value, pos)
                                path.append(node)
                    key = only(row, 7)
                    items.append({"rowIndex":row_index, "stepIndex":step_index,
                                  "graphId":str(num(key, 2)), "nodePath":path,
                                  "inPinId":num(step, 2), "outPinId":num(step, 3),
                                  "recordBase64":encode(step)})
                total += 1
    return {"source":"recorded-3006", "items":items, "total":total,
            "nextOffset":min(start+len(items),total)}


def follow(account, session, cursor, wait_ms, *, store=content.immutable, fetch=None):
    baseline = not cursor
    previous = {}
    if cursor:
        saved = json.loads(fetch(cursor) if fetch else content.blob_path(cursor).read_bytes())
        if not isinstance(saved,dict) or saved.get("format")!="debug-follow-v1" or saved.get("session")!=session:
            raise Failure("INVALID_CURSOR","日志游标不属于此会话")
        previous = saved["files"]
    directory = Path(account)/"Beyond_Debug_Log" if account else None
    deadline = time.monotonic()+wait_ms/1000
    while True:
        events = []
        current = dict(previous)
        for path in sorted(directory.glob("*.gia")) if directory else []:
            try:
                if path.is_symlink() or (hasattr(path,"is_junction") and path.is_junction()):continue
                with path.open("rb") as reader:
                    header = reader.read(8)
                    length = int.from_bytes(header[4:8],"big")
                    data = reader.read(length) if length and len(header)==8 and length<=path.stat().st_size-8 else b""
            except (FileNotFoundError,PermissionError):continue
            if not data or len(data)!=length:continue
            digest = hashlib.sha256(data).hexdigest()
            old = previous.get(path.name)
            if old and old["sha256"]==digest:continue
            try:
                rows = values(data,1)
                if not all(isinstance(row,bytes) for row in rows):raise ValueError("invalid row")
            except ValueError:
                continue  # An active writer can replace the body before updating its length.
            def rows_hash(items):
                h = hashlib.sha256()
                for row in items:h.update(message(1,row))
                return h.hexdigest()
            current[path.name] = {"sha256":digest,"rows":len(rows),"rowHash":rows_hash(rows)}
            if baseline:continue
            first = 0
            change = "created" if not old else "replaced"
            if old and len(rows)>=old["rows"] and rows_hash(rows[:old["rows"]])==old["rowHash"]:
                first = old["rows"]
                change = "appended"
            if len(rows)>first:
                events.append({"file":path.name,"change":change,"firstRow":first,"rows":len(rows)-first,
                               "blob":store(b"".join(message(1,row) for row in rows[first:]))})
        if baseline or events or time.monotonic()>=deadline:
            state = {"format":"debug-follow-v1","session":session,"files":current}
            token = store(json.dumps(state,sort_keys=True).encode())
            return {"source":"Beyond_Debug_Log","baseline":baseline,"events":events,"cursor":token["uri"]}
        time.sleep(min(.25,max(0,deadline-time.monotonic())))
