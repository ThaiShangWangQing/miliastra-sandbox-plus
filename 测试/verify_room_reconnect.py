"""Authenticated room reconnection test using two local NativeSession peers.

Use the bundled Python and pass NativeSession.exe. A loopback-only fault switch
forwards opaque bytes in memory. It never terminates TLS, inspects or logs
traffic, accesses real levels, or connects to anything outside this test.
"""
from contextlib import ExitStack
from pathlib import Path
import select
import socket
import sys
import tempfile
import threading
import time
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verify_room import SHARED, TARGET, original, instance, until


class FaultSwitch:
    """Single active test connection, with a one-way loss and hard outage."""
    def __init__(self, port):
        self.remote = ("127.0.0.1", port)
        self.listener = socket.socket()
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(4)
        self.listener.settimeout(.1)
        self.port = self.listener.getsockname()[1]
        self.done = threading.Event()
        self.noreply = threading.Event()
        self.offline = threading.Event()
        self.cut = threading.Event()
        self.attempt = threading.Event()
        self.worker = threading.Thread(target=self.serve, daemon=True)
        self.worker.start()

    def close(self):
        self.done.set()
        self.worker.join(4)
        self.listener.close()
        assert not self.worker.is_alive()

    def outage(self):
        self.cut.clear()
        self.attempt.clear()
        self.offline.set()
        assert self.cut.wait(3)

    def restore(self):
        self.noreply.clear()
        self.offline.clear()

    def serve(self):
        while not self.done.is_set():
            try:
                down, _ = self.listener.accept()
            except socket.timeout:
                continue
            with down:
                if self.offline.is_set():
                    self.attempt.set()
                    continue
                down.settimeout(1)
                try:
                    with socket.create_connection(self.remote, timeout=1) as up:
                        while not self.done.is_set() and not self.offline.is_set():
                            ready = select.select([up,down], [], [], .025)[0]
                            for src in ready:
                                chunk = src.recv(65536)
                                if not chunk:
                                    raise EOFError()
                                if src is down:
                                    up.sendall(chunk)
                                elif not self.noreply.is_set():
                                    down.sendall(chunk)
                except (OSError,EOFError):
                    pass
                finally:
                    if self.offline.is_set():
                        self.cut.set()


def check(exe, folder):
    def sample(name):
        p = folder / name / "123456/Beyond_Local_Save_Level/777/777.gil"
        p.parent.mkdir(parents=True)
        p.write_bytes(original())
        return p

    with ExitStack() as stack:
        host = stack.enter_context(instance(exe,sample("host")))
        lobby = stack.enter_context(instance(exe,sample("lobby")))
        room = host.room("host",name="owner",address="127.0.0.1",port=0,mode="limited",selected=[TARGET])
        parts = room["invitation"].split(":")
        assert len(parts)==5 and parts[1]=="127.0.0.1"
        switch = FaultSwitch(int(parts[2]))
        stack.callback(switch.close)
        parts[2] = str(switch.port)
        draft = lobby.room("prepare",invitation=":".join(parts),name="test-guest",folder=str(folder/"receive"))
        guest = stack.enter_context(instance(exe,Path(draft["file"]),draft["resume"]))
        until("join",lambda: guest.room("state")["members"]==2)
        def count(peer,text):
            return sum(line["sender"]=="test-guest" and line["text"]==text for line in peer.room("state")["recent"])
        def both(value):
            try:
                return host.coords()[SHARED]==guest.coords()[SHARED]==value
            except (PermissionError,FileNotFoundError):
                # Wait for the in-progress atomic replacement to complete.
                return False

        guest.move(1,10)
        until("initial roundtrip",lambda:both((10,2)))
        switch.outage()
        until("first disconnect",lambda:guest.room("state")["phase"]=="reconnecting")
        host.move(2,3)
        switch.restore()
        until("automatic recovery",lambda:both((10,3)) and guest.room("state")["reconnects"]>=1)
        print("PASS automatic reconnect without manual retry",flush=True)
        barrier=uuid.uuid4().hex
        guest.room("chat",text=barrier)
        until("tick",lambda:count(guest,barrier)==1)
        # Drop only replies so the host commits the request, then sever the
        # connection before the guest receives the receipt for that serial.
        label="once-"+uuid.uuid4().hex
        switch.noreply.set()
        guest.room("chat",text=label)
        until("committed but not acknowledged",lambda:count(host,label)==1)
        assert count(guest,label)==0
        switch.outage()
        until("outage",lambda:guest.room("state")["phase"]=="reconnecting" and host.room("state")["awaiting"]==1)
        assert switch.attempt.wait(4),"automatic retry not observed"
        host.move(1,11)
        guest.move(2,32)
        queued="queued-"+uuid.uuid4().hex
        guest.room("chat",text=queued)
        assert host.coords()[SHARED]==(11,3) and guest.coords()[SHARED]==(10,32)
        assert count(host,queued)==0
        switch.restore()
        guest.room("retry")
        until("merge after reconnect",lambda:both((11,32)) and count(guest,queued)==1)
        for peer in (host,guest):
            state=peer.room("state")
            assert state["reconnects"]>=2 and state["members"]==2 and not state["conflicts"]
            assert count(peer,label)==count(peer,queued)==1
        print("PASS automatic reconnect attempt, manual retry, two offline edits, lost reply and exactly-once chat",flush=True)

        # Leave during another outage must never claim a completed sync.
        switch.outage()
        until("guest offline",lambda:guest.room("state")["phase"]=="reconnecting")
        guest.move(2,42)
        guest.room("stop",rejected=True)
        assert not guest.room("state")["finished"] and guest.coords()[SHARED]==(11,42)
        assert host.coords()[SHARED]==(11,32)
        switch.restore()
        guest.room("retry")
        until("late edit before exit",lambda:both((11,42)))
        until("final acknowledgement",lambda:guest.room("state")["finished"])
        assert host.room("state")["members"]==1
        assert host.room("stop")["finished"]
        assert guest.file.exists() and guest.coords()[SHARED]==(11,42)
        print("PASS offline close rejected, final edit replayed, peer acknowledgement and retained copy",flush=True)


if __name__=="__main__":
    if not __debug__:
        raise RuntimeError("Assertions required")
    with tempfile.TemporaryDirectory(prefix="RoomReconnect-") as tmp:
        check(Path(sys.argv[1]).resolve(strict=True),Path(tmp))
