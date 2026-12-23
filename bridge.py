import json
import os
from queue import Queue
import sys
from threading import Thread
import time

import modal
from modal.types import InputStatus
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


def wait_for_result(pending, wait, control):
    # 結果待ちの間もキャンセルを受け付ける。標準入力の EOF は停止要求ではない。
    events = Queue()

    def read_control():
        if control() == b"C":
            events.put(("cancel", None))

    def get_result():
        try:
            events.put(("result", pending.get(timeout=wait)))
        except Exception as error:
            events.put(("error", error))

    Thread(target=read_control, daemon=True).start()
    Thread(target=get_result, daemon=True).start()
    kind, value = events.get()
    if kind == "result":
        return value
    if kind == "error":
        raise value
    try:
        pending.cancel()
    except Exception as error:
        return None, "cancel", type(error).__name__
    # 呼び出しグラフは反映が遅れるため、対象 ID の終了を観測した場合だけ確定する。
    for _ in range(5):
        try:
            if any(node.function_call_id == pending.object_id and node.status == InputStatus.TERMINATED
                   for node in pending.get_call_graph()):
                return None, "cancel", "Terminated"
        except Exception:
            break
        time.sleep(1)
    return None, "cancel", "Unconfirmed"


def call(request_id, params, *, studio=None, wait=14 * 60, gpu="Default", control=None):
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
        params = params.copy()
        seconds = params.pop("keepWarmSeconds", None)
        options = {}
        if seconds is not None:
            if type(seconds) is not int or not 2 <= seconds <= 3600:
                return None, "input", "InvalidKeepWarmSeconds"
            options["scaledown_window"] = seconds
        if gpu != "Default":
            options["gpu"] = gpu
        if options:
            studio = studio.with_options(**options)
        generate = studio().generate
        stage = "enqueue"
        pending = generate.spawn(request_id, params)
        print(f"ANIMA_CALL {pending.object_id}", file=sys.stderr, flush=True)
        stage = "remote"
        try:
            if control is not None:
                return wait_for_result(pending, wait, control)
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
        gpu = sys.argv[2]
        # 先読みされた制御文字も同じバッファで読む。待機スレッドが終了時に
        # sys.stdin のロックを保持しないよう、専用の読み取り口を使う。
        requests = open(sys.stdin.fileno(), "rb", closefd=False)
        params = json.loads(requests.readline())
    except (IndexError, ValueError) as error:
        png, step, reason = None, "input", type(error).__name__
    else:
        png, step, reason = call(request_id, params, gpu=gpu, control=lambda: requests.read(1))
    if reason:
        sys.stdout.buffer.write(f"{step}:{reason}".encode("ascii"))
        sys.exit(1)
    sys.stdout.buffer.write(png)
