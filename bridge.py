import json
import os
import sys

import modal
from modal.environments import Environment
from modal.exception import NotFoundError


def diagnose_lookup(app, environment):
    # SDK のエラー本文は保存せず、読み取り専用で参照先を切り分ける。
    stage = "Environment"
    try:
        Environment.from_name(environment).hydrate()
        stage = "App"
        modal.App.lookup(app, environment_name=environment, create_if_missing=False)
    except NotFoundError:
        return f"{stage}NotFound"
    except Exception as error:
        return f"StudioLookupNotFound.{stage}Check{type(error).__name__}"
    return "StudioLookupNotFound.AppExists"


def call(request_id, params, *, studio=None, wait=14 * 60):
    app = os.getenv("ANIMA_MODAL_APP") or "anima-studio"
    environment = os.getenv("ANIMA_MODAL_ENVIRONMENT") or "main"
    stage = "lookup"
    try:
        if studio is None:
            try:
                studio = modal.Cls.from_name(app, "Studio", environment_name=environment)
                studio.hydrate()
            except NotFoundError:
                return None, stage, diagnose_lookup(app, environment)
        else:
            studio.hydrate()
        stage = "method"
        generate = studio().generate
        stage = "enqueue"
        pending = generate.spawn(request_id, params)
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
