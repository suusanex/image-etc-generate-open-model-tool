import json
import os
import sys

import modal


def call(request_id, params, *, studio=None, wait=14 * 60):
    stage = "lookup"
    try:
        if studio is None:
            studio = modal.Cls.from_name(
                os.getenv("ANIMA_MODAL_APP") or "anima-studio", "Studio",
                environment_name=os.getenv("ANIMA_MODAL_ENVIRONMENT") or "main",
            )
        studio.hydrate()
        stage = "enqueue"
        pending = studio().generate.spawn(request_id, params)
        print(f"ANIMA_CALL {pending.object_id}", file=sys.stderr, flush=True)
        stage = "remote"
        try:
            return pending.get(timeout=wait)
        except TimeoutError:
            stage = "cancel"
            pending.cancel()
            return None, "remote", "WaitTimeoutCancelRequested"
    except Exception as error:
        return None, stage, type(error).__name__


if __name__ == "__main__":
    try:
        request_id = sys.argv[1]
        params = json.load(sys.stdin.buffer)
    except (IndexError, ValueError) as error:
        png, step, reason = None, "input", type(error).__name__
    else:
        png, step, reason = call(request_id, params)
    if reason:
        sys.stdout.buffer.write(f"{step}:{reason}".encode("ascii"))
        sys.exit(1)
    sys.stdout.buffer.write(png)
