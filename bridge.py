import json
import os
from queue import Queue
import sys
from threading import Lock, Thread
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


class StudioCache:
    """連続生成で Cls lookup / hydrate / with_options を再利用する。失敗はキャッシュしない。"""

    def __init__(self):
        self._base = {}
        self._configured = {}

    def resolve(self, app, environment, gpu, seconds):
        if seconds is not None and (type(seconds) is not int or not 2 <= seconds <= 3600):
            return None, "input", "InvalidKeepWarmSeconds"
        cfg_key = (app, environment, gpu, seconds)
        if cfg_key in self._configured:
            return self._configured[cfg_key], None, None
        base_key = (app, environment)
        base = self._base.get(base_key)
        if base is None:
            try:
                base = modal.Cls.from_name(app, "Studio", environment_name=environment)
                base.hydrate()
            except NotFoundError:
                return None, "lookup", diagnose_lookup(app, environment)
            except Exception as error:
                return None, "lookup", type(error).__name__
            self._base[base_key] = base
        options = {}
        if seconds is not None:
            options["scaledown_window"] = seconds
        if gpu != "Default":
            options["gpu"] = gpu
        try:
            configured = base.with_options(**options) if options else base
        except Exception as error:
            return None, "method", type(error).__name__
        self._configured[cfg_key] = configured
        return configured, None, None


def wait_for_result(pending, wait, control):
    # 結果待ちの間もキャンセルを受け付ける。標準入力の EOF / 空トークンは停止要求ではない。
    events = Queue()

    def read_control():
        token = control()
        if token in (b"C", b"T"):
            events.put(("cancel", token == b"T"))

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
        if value:
            pending.cancel(terminate_containers=True)
        else:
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


def call(request_id, params, *, studio=None, cache=None, wait=14 * 60, gpu="Default", control=None, on_call=None):
    app = os.getenv("ANIMA_MODAL_APP") or "anima-studio"
    environment = os.getenv("ANIMA_MODAL_ENVIRONMENT") or "main"
    stage = "lookup"
    try:
        params = params.copy()
        seconds = params.pop("keepWarmSeconds", None)
        if seconds is not None and (type(seconds) is not int or not 2 <= seconds <= 3600):
            return None, "input", "InvalidKeepWarmSeconds"
        if studio is None and cache is not None:
            studio, err_stage, err_reason = cache.resolve(app, environment, gpu, seconds)
            if err_reason is not None:
                return None, err_stage, err_reason
            stage = "method"
        else:
            if studio is None:
                try:
                    studio = modal.Cls.from_name(app, "Studio", environment_name=environment)
                    studio.hydrate()
                except NotFoundError:
                    return None, stage, diagnose_lookup(app, environment)
            else:
                studio.hydrate()
            stage = "method"
            options = {}
            if seconds is not None:
                options["scaledown_window"] = seconds
            if gpu != "Default":
                options["gpu"] = gpu
            if options:
                studio = studio.with_options(**options)
        generate = studio().generate
        stage = "enqueue"
        # 旧デプロイが新しい生成条件を無視して固定モデルで成功するのを防ぐ。
        if "unetName" in params:
            unet_name = params.pop("unetName")
            pending = generate.spawn(request_id, params, unet_name=unet_name)
        else:
            pending = generate.spawn(request_id, params)
        if on_call is not None:
            on_call(pending.object_id)
        else:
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


def _write_event(outstream, payload):
    outstream.write(json.dumps(payload, separators=(",", ":")).encode("ascii") + b"\n")
    outstream.flush()


def run_worker(instream, outstream, *, cache=None, wait=14 * 60):
    """常駐ワーカー: stdin 読取スレッドを1本に限定し、generate / cancel を多重化する。"""
    if cache is None:
        cache = StudioCache()
    requests = Queue()
    lock = Lock()
    active_id = None
    active_cancel = None
    queued_ids = set()
    early_cancels = {}

    def read_commands():
        nonlocal active_id, active_cancel
        try:
            while True:
                line = instream.readline()
                if not line:
                    break
                try:
                    msg = json.loads(line)
                except ValueError:
                    continue
                if not isinstance(msg, dict):
                    continue
                cmd = msg.get("cmd")
                if cmd == "generate":
                    gen_rid = msg.get("requestId")
                    if isinstance(gen_rid, str) and gen_rid:
                        with lock:
                            queued_ids.add(gen_rid)
                    requests.put(msg)
                elif cmd == "cancel":
                    rid = msg.get("requestId")
                    if not isinstance(rid, str) or not rid:
                        continue
                    token = b"T" if msg.get("terminateContainers") else b"C"
                    with lock:
                        if rid == active_id and active_cancel is not None:
                            active_cancel.put(token)
                        elif rid in queued_ids:
                            early_cancels[rid] = token
        finally:
            requests.put(None)

    reader = Thread(target=read_commands, daemon=True)
    reader.start()

    while True:
        req = requests.get()
        if req is None:
            break
        rid = req.get("requestId")
        gpu = req.get("gpu", "Default")
        params = req.get("params")
        if not isinstance(rid, str) or not rid or not isinstance(params, dict):
            if isinstance(rid, str):
                with lock:
                    queued_ids.discard(rid)
                    early_cancels.pop(rid, None)
            _write_event(outstream, {"event": "error", "requestId": rid if isinstance(rid, str) else "",
                                     "code": "input:InvalidRequest"})
            continue

        cancel_q = Queue()
        pre_cancelled = False
        with lock:
            queued_ids.discard(rid)
            active_id = rid
            active_cancel = cancel_q
            if rid in early_cancels:
                early_cancels.pop(rid)
                pre_cancelled = True

        try:
            if pre_cancelled:
                _write_event(outstream, {"event": "error", "requestId": rid, "code": "cancel:Terminated"})
                continue

            def emit_call(call_id):
                _write_event(outstream, {"event": "call", "requestId": rid, "callId": call_id})

            png, step, reason = call(rid, params, cache=cache, wait=wait, gpu=gpu,
                                     control=cancel_q.get, on_call=emit_call)
            if reason:
                _write_event(outstream, {"event": "error", "requestId": rid, "code": f"{step}:{reason}"})
            else:
                _write_event(outstream, {"event": "result", "requestId": rid, "size": len(png)})
                outstream.write(png)
                outstream.flush()
        finally:
            with lock:
                active_id = None
                active_cancel = None
                early_cancels.pop(rid, None)
                cancel_q.put(b"")


if __name__ == "__main__":
    if len(sys.argv) >= 2 and sys.argv[1] == "--worker":
        worker_in = open(sys.stdin.fileno(), "rb", closefd=False)
        run_worker(worker_in, sys.stdout.buffer)
        sys.exit(0)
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
