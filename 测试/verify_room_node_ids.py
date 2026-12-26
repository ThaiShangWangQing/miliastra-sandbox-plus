"""Two edits based on one room revision, through real local NativeSession peers.

Run on Windows with the bundled interpreter:
    python -I -B 测试/verify_room_node_ids.py <NativeSession.exe>
No WPF, game, external network or existing level is accessed.
"""
import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import hashlib
from pathlib import Path
import struct
import sys
import tempfile
import time
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verify_room import SHARED, PRIVATE, TARGET, instance, original, until, n, m, num, only, values, pipe_call

GRAPH = {"family": "20000", "id": str(SHARED)}


def encoded(raw):
    return base64.b64encode(raw).decode("ascii")


def shape(peer):
    """Compare by saved identity, including references from preexisting nodes."""
    try:
        raw = peer.file.read_bytes()
    except (PermissionError,FileNotFoundError):
        # The two directory entries can be in transition during File.Replace.
        # Only the read-side polling loop may retry. Never replay a commit.
        return None
    section = only(raw[20:-4], 10)
    body, = [only(row, 1) for row in values(section, 1) if num(only(only(row, 1), 1), 5) == SHARED]
    result = {}
    for node in values(body, 3):
        node_id = only(node, 1)
        assert node_id not in result
        x = struct.unpack("<f", only(node, 5))[0]
        links = sorted(only(edge, 1) for pin in values(node, 4) for edge in values(pin, 5))
        result[node_id] = (x, links)
    return result


def commit(peer, x1, x2, new_id, new_x, target):
    def step(name, **kw):
        return {"operation": name, "arguments": dict(GRAPH, **kw)}

    definition = n(1, 10001) + n(2, 20000) + n(3, 22000) + n(5, 1)
    location = struct.pack("<BfBf", 45, new_x, 53, 7)
    endpoint = n(1, 1)

    def link(node_id):
        return n(1, node_id) + m(2, endpoint) + m(3, endpoint)

    pin = m(1, n(1, 2)) + m(2, n(1, 2)) + m(5, link(target))
    node = n(1, new_id) + m(2, definition) + m(3, definition) + m(4, pin) + location
    steps = [step("node.add", nodeId=str(new_id), recordBase64=encoded(node)),
             step("edge.connect", nodeId="1", pinKeyBase64=encoded(n(1, 2)), linkBase64=encoded(link(new_id)))]
    for node_id, x in ((1, x1), (2, x2)):
        if x is not None:
            steps.append(step("node.move", nodeId=str(node_id), position={"x": x, "y": 7}))
    reply = pipe_call(peer.sid, "transaction", expectedRevision=hashlib.sha256(peer.file.read_bytes()).hexdigest(),
                      changes=steps, requestId=uuid.uuid4().hex, preview=False)
    assert reply["status"] == "ok", reply.get("error")


def simultaneous(host, guest, left, right):
    # A chat roundtrip is the synchronization barrier. Both commits start just
    # after the guest has received the latest host acknowledgement.
    label = "join-" + uuid.uuid4().hex
    guest.room("chat", text=label)
    until("peer barrier", lambda: any(row["text"] == label for row in guest.room("state")["recent"]))
    with ThreadPoolExecutor(max_workers=2) as pool:
        a = pool.submit(commit, host, *left)
        b = pool.submit(commit, guest, *right)
        a.result()
        b.result()


def check(exe, folder, mode):
    def sample(name):
        p = folder / name / "123456/Beyond_Local_Save_Level/777/777.gil"
        p.parent.mkdir(parents=True)
        p.write_bytes(original())
        return p

    with ExitStack() as stack:
        host = stack.enter_context(instance(exe, sample("host")))
        lobby = stack.enter_context(instance(exe, sample("lobby")))
        room = host.room("host", name="owner", address="127.0.0.1", port=0, mode=mode,
                         selected=[TARGET] if mode == "limited" else None)
        draft = lobby.room("prepare", invitation=room["invitation"], name="guest", folder=str(folder/"copy"))
        guest = stack.enter_context(instance(exe, Path(draft["file"]), draft["resume"]))
        until("joined", lambda: guest.room("state")["members"] == 2)
        peers = host, guest
        assert host.coords()[PRIVATE] == (1, 2)
        if mode == "limited":
            assert PRIVATE not in guest.coords()
        # Both branches add node 3, each with an inbound and outbound edge.
        simultaneous(host, guest, (None, None, 3, 31, 1), (None, None, 3, 32, 2))
        first = {1: (1, [3, 4]), 2: (2, []), 3: (31, [1]), 4: (32, [2])}
        until("automatic ID reconciliation", lambda: all(shape(p) == first for p in peers))
        for p in peers:
            entry, = p.room("state")["remaps"]
            assert entry == {"key": "g/"+TARGET, "from": "3", "to": "4", "peer": "guest"}, entry
        print("PASS", mode, "automatic 3->4, both inbound and outbound links, two remap logs", flush=True)

        # Both sides also alter the positions of the two existing nodes.
        simultaneous(host, guest, (101, 201, 5, 51, 1), (102, 202, 5, 52, 2))

        def questions():
            return host.room("state")["conflicts"]

        until("two conflict rows", lambda: len(questions()) == 2)
        before = questions()
        assert before[0]["id"] != before[1]["id"]
        assert all(row["peer"] == "guest" and row["key"] == "g/"+TARGET for row in before)
        assert all(row["local"] != row["remote"] and row["basis"] for row in before)
        owner_before = host.file.read_bytes()
        guest_before = guest.file.read_bytes()
        host.room("resolve", choices=[dict(id=before[0]["id"], choice="local")])
        # The next attempt must leave this partial choice in place.
        time.sleep(.9)
        one, = questions()
        assert one == before[1]
        assert host.file.read_bytes() == owner_before and guest.file.read_bytes() == guest_before
        host.room("stop", rejected=True)
        # A subsequent real edit makes both decisions stale.
        host.move(1, 111)
        stale = {row["id"] for row in before}
        until("recomputed rows", lambda: len(rows := questions()) == 2 and stale.isdisjoint(row["id"] for row in rows))
        host.room("resolve", choices=[dict(id=before[1]["id"], choice="remote")], rejected=True)
        current = questions()
        assert len(current) == 2
        for i in (1, 2):
            row, = [r for r in current if f"节点 {i} /" in r["path"]]
            assert str(111 if i == 1 else 201) in row["local"] and str(102 if i == 1 else 202) in row["remote"]
        # The guest continues editing its own newly created 5 while the
        # owner is deciding. It also takes the host's chosen 6 for a new
        # node, which must itself move to 7 including both its references.
        guest.move(5, 555)
        commit(guest, None, None, 6, 666, 5)
        guest.room("resolve", choices=[dict(id=current[0]["id"], choice="local")], rejected=True)
        first_id, = [r["id"] for r in current if "节点 1 /" in r["path"]]
        second_id, = [r["id"] for r in current if "节点 2 /" in r["path"]]
        host.room("resolve", choices=[dict(id=first_id, choice="local")])
        assert [r["id"] for r in questions()] == [second_id]
        host.room("resolve", choices=[dict(id=second_id, choice="remote")])
        final = {1: (111, [3, 4, 5, 6, 7]), 2: (202, []), 3: (31, [1]), 4: (32, [2]),
                 5: (51, [1]), 6: (555, [2]), 7: (666, [6])}
        until("mixed resolution and edit in flight", lambda: all(shape(p) == final for p in peers))
        assert not questions() and not guest.room("state")["conflicts"]
        for p in peers:
            moves = [(v["from"], v["to"]) for v in p.room("state")["remaps"]]
            assert moves == [("3", "4"), ("5", "6")] + ([("6", "7")] if p is guest else []), moves
        assert host.coords()[PRIVATE] == (1, 2)
        assert host.room("stop")["finished"]
        print("PASS", mode, "two choices, stale rejection, 5->6 and secondary 6->7 collision while in flight", flush=True)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Assertions required")
    exe = Path(sys.argv[1]).resolve(strict=True)
    for mode in ("limited", "full"):
        with tempfile.TemporaryDirectory(prefix="RoomIds-") as folder:
            check(exe, Path(folder), mode)
