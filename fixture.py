import base64
import json
import os
import sys

p = json.loads(sys.stdin.buffer.readline())
assert p["prompt"] == "synthetic-検査" and p["negative"] == "exclude-test"
assert p["sampler"] == "er_sde"
assert p["keepWarmSeconds"] == (73 if p["seed"] == 46 else 60)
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
if p["seed"] == 42:
    sys.stdout.write("execute:node7.OutOfMemoryError")
    sys.exit(1)
if p["seed"] == 46:
    assert os.environ.get("ANIMA_MODAL_APP") == "config-app"
    assert os.environ.get("ANIMA_MODAL_ENVIRONMENT") == "config-env"
if p["seed"] == 43:
    sys.stdout.write("remote:WaitTimeoutCancelRequested")
    sys.exit(1)
sys.stdout.buffer.write(base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
