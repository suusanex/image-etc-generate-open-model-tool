import base64
import json
import os
from queue import Queue
import sys
from threading import Lock, Thread

PNG_BYTES = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
)


def write_event(payload):
    sys.stdout.buffer.write(json.dumps(payload, separators=(",", ":")).encode("ascii") + b"\n")
    sys.stdout.buffer.flush()


def run_worker():
    requests = Queue()
    lock = Lock()
    active_id = None
    active_cancel = None
    queued_ids = set()
    early_cancels = {}
    call_count = 0

    def read_commands():
        nonlocal active_id, active_cancel
        try:
            while True:
                line = sys.stdin.buffer.readline()
                if not line:
                    break
                msg = json.loads(line)
                cmd = msg.get("cmd")
                if cmd == "generate":
                    gen_rid = msg.get("requestId")
                    if isinstance(gen_rid, str) and gen_rid:
                        with lock:
                            queued_ids.add(gen_rid)
                    requests.put(msg)
                elif cmd == "cancel":
                    rid = msg.get("requestId")
                    term = bool(msg.get("terminateContainers"))
                    with lock:
                        if rid == active_id and active_cancel is not None:
                            active_cancel.put(term)
                        elif rid in queued_ids:
                            early_cancels[rid] = term
        finally:
            requests.put(None)

    Thread(target=read_commands, daemon=True).start()

    while True:
        req = requests.get()
        if req is None:
            break
        rid = req["requestId"]
        gpu = req["gpu"]
        p = req["params"]
        assert p["prompt"] in ("synthetic-検査", "synthetic-更新後") and p["negative"] == "exclude-test"
        assert p["sampler"] in ("er_sde", "euler")
        if p["seed"] == 10:
            assert p["unetName"] == "custom.safetensors" and p["scheduler"] == "sgm_uniform"
            assert (p["sampler"], p["steps"], p["cfg"], p["shift"]) == ("euler", 23, 5.5, 2.75)
            assert "model" not in p and "preset" not in p
        assert p["seed"] >= 0 and len(rid) == 32
        print(p, file=sys.stderr, flush=True)

        cancel_q = Queue()
        with lock:
            queued_ids.discard(rid)
            active_id = rid
            active_cancel = cancel_q
            pre = early_cancels.pop(rid, None)

        try:
            if p["seed"] == 44:
                write_event({"event": "error", "requestId": rid, "code": "lookup:AppNotFound"})
                continue
            call_count += 1
            write_event({"event": "call", "requestId": rid, "callId": f"fc-worker{call_count:04d}"})
            if p["seed"] == 45:
                assert gpu == "A10"
                term = pre if pre is not None else cancel_q.get(timeout=5)
                assert term is False
                write_event({"event": "error", "requestId": rid, "code": "cancel:Terminated"})
                continue
            if p["seed"] == 47:
                assert gpu == "L40S"
                term = pre if pre is not None else cancel_q.get(timeout=5)
                assert term is True
                write_event({"event": "error", "requestId": rid, "code": "cancel:Terminated"})
                continue
            if p["seed"] == 42:
                write_event({"event": "error", "requestId": rid, "code": "execute:node7.OutOfMemoryError"})
                continue
            if p["seed"] == 43:
                write_event({"event": "error", "requestId": rid, "code": "remote:WaitTimeoutCancelRequested"})
                continue
            if p["seed"] == 46:
                assert os.environ.get("ANIMA_MODAL_APP") == "config-app"
                assert os.environ.get("ANIMA_MODAL_ENVIRONMENT") == "config-env"
                assert p["keepWarmSeconds"] == 73
            write_event({"event": "result", "requestId": rid, "size": len(PNG_BYTES)})
            sys.stdout.buffer.write(PNG_BYTES)
            sys.stdout.buffer.flush()
        finally:
            with lock:
                active_id = None
                active_cancel = None
                early_cancels.pop(rid, None)


if len(sys.argv) >= 2 and sys.argv[1] == "--worker":
    run_worker()
    sys.exit(0)

p = json.loads(sys.stdin.buffer.readline())
assert p["prompt"] == "synthetic-検査" and p["negative"] == "exclude-test"
assert p["sampler"] == "er_sde"
assert p["keepWarmSeconds"] == (73 if p["seed"] == 46 else 15)
assert p["seed"] >= 0 and len(sys.argv[1]) == 32
print(p, file=sys.stderr)
if p["seed"] == 44:
    sys.stdout.write("lookup:AppNotFound")
    sys.exit(1)
print("ANIMA_CALL fc-fixture0123", file=sys.stderr, flush=True)
if p["seed"] == 45:
    assert sys.argv[2] == "A10" and sys.stdin.buffer.read(1) == b"C"
    sys.stdout.write("cancel:Terminated")
    sys.exit(1)
if p["seed"] == 47:
    assert sys.argv[2] == "L40S" and sys.stdin.buffer.read(1) == b"T"
    sys.stdout.write("cancel:Terminated")
    sys.exit(1)
if p["seed"] == 42:
    sys.stdout.write("execute:node7.OutOfMemoryError")
    sys.exit(1)
if p["seed"] == 46:
    assert os.environ.get("ANIMA_MODAL_APP") == "config-app"
    assert os.environ.get("ANIMA_MODAL_ENVIRONMENT") == "config-env"
if p["seed"] == 43:
    sys.stdout.write("remote:WaitTimeoutCancelRequested")
    sys.exit(1)
sys.stdout.buffer.write(PNG_BYTES)
