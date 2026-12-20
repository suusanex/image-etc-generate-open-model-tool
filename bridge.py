import json
import sys

import modal


def call(request_id, params):
    stage = "lookup"
    try:
        studio = modal.Cls.from_name("anima-studio", "Studio")
        studio.hydrate()
        stage = "remote"
        return studio().generate.remote(request_id, params)
    except Exception as error:
        return None, stage, type(error).__name__


if __name__ == "__main__":
    png, step, reason = call(sys.argv[1], json.load(sys.stdin.buffer))
    if reason:
        sys.stdout.buffer.write(f"{step}:{reason}".encode("ascii"))
        sys.exit(1)
    sys.stdout.buffer.write(png)
