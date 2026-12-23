"""Read length-delimited protobuf fields without reserializing their contents."""
def varint(data, pos):
    result = 0
    for shift in range(0, 70, 7):
        if pos >= len(data):
            break
        value = data[pos]
        pos += 1
        result |= (value & 127) << shift
        if value < 128:
            return result, pos
    raise ValueError("invalid varint")


def fields(data):
    pos = 0
    while pos < len(data):
        tag, pos = varint(data, pos)
        number, wire = divmod(tag, 8)
        if number == 0:
            raise ValueError("invalid field")
        if wire == 0:
            value, pos = varint(data, pos)
        else:
            if wire == 2:
                length, pos = varint(data, pos)
            elif wire in (1, 5):
                length = 8 if wire == 1 else 4
            else:
                raise ValueError("unexpected wire type")
            if length > len(data)-pos:
                raise ValueError("incomplete field")
            value = data[pos:pos+length]
            pos += length
        yield number, wire, value

def uint(value):
    out = bytearray()
    while value >= 128:
        out.append(128 | (value & 127))
        value >>= 7
    out.append(value)
    return bytes(out)


def number(key, value):
    return uint(key << 3) + uint(value)


def message(key, value):
    return uint((key << 3) | 2) + uint(len(value)) + value


def values(data, field):
    return [value for key, wire, value in fields(data) if key == field]


def only(data, field):
    items = values(data, field)
    if len(items) != 1:
        raise ValueError(f"expected exactly one field {field}")
    return items[0]


SERVER_GRAPH = number(2, 5)
CLIENT_GRAPH = number(2, 1) + number(3, 3)
SCRIPT = number(2, 30)
SIGNAL = number(2, 300) + number(3, 1)
# CN 7.3 native graph registry. Keep the graph family distinct from the
# family used to look up node definitions, particularly for 20010 and 20002.
# family: (directory category, directory page, GIA document category, node base)
GRAPH_REGISTRY = {
    20000: (4, 800, 9, 20000),
    20001: (13, 2100, 10, 20001),
    20002: (14, 2200, 11, 20002),
    20003: (15, 2300, 22, 20000),
    20004: (16, 2400, 23, 20000),
    20005: (20, 4300, 46, 20000),
    20006: (57, 6300, 47, 20001),
    20007: (58, 6600, 51, 20007),
    20008: (59, 6700, 52, 20002),
    20009: (60, 6800, 53, 20007),
    20010: (67, 7400, 64, 20002),
}
GRAPH_GROUP = {family: SERVER_GRAPH if base == 20000 else CLIENT_GRAPH
               for family, (_, _, _, base) in GRAPH_REGISTRY.items()}
# Singleton signal document key observed in both 7.2 full snapshots.
SIGNAL_DOCUMENT_ID = 0x40000001


def append_resource(groups, kind, resource_id, payload_field, record):
    key = kind + number(4, resource_id)
    document = message(1, key) + message(payload_field, message(1, record))
    groups.setdefault(kind, []).append((key, document))


def graph_packets(path):
    data = path.read_bytes()
    if len(data) < 24 or int.from_bytes(data[16:20], "big") != len(data)-24:
        raise ValueError("unsupported GIL container")
    sections = {key: value for key, wire, value in fields(data[20:-4])
                if wire == 2 and key in (6, 10, 50)}
    packets = [(1010, message(1, directory) + number(2, 5))
               for directory in values(sections.get(6, b""), 1)]
    graph_section = sections.get(10, b"")
    groups = {}
    for graph in values(graph_section, 1):
        identifier = only(only(graph, 1), 1)
        kind = GRAPH_GROUP.get(only(identifier, 2))
        if kind is not None:
            append_resource(groups, kind, only(identifier, 5), 20, graph)
    for script in values(sections.get(50, b""), 1):
        append_resource(groups, SCRIPT, only(script, 1), 30, script)
    for signal in values(graph_section, 5):
        append_resource(groups, SIGNAL, SIGNAL_DOCUMENT_ID, 24, signal)

    snapshot = bytearray()
    for kind, entries in groups.items():
        keys = b"".join(message(2, key) for key, _ in entries)
        docs = b"".join(message(3, document) for _, document in entries)
        snapshot.extend(message(1, message(1, kind) + keys + docs))
    if snapshot:
        packets.append((1017, bytes(snapshot) + message(2, number(3, 1))))
    return packets
