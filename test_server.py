from io import BytesIO
import json
import subprocess
import sys
from pathlib import Path
import unittest
from unittest.mock import Mock, patch
from threading import Event
from urllib.error import HTTPError

import bridge
import server


class Checks(unittest.TestCase):
    def setUp(self):
        self.p = json.loads(Path("generation.example.json").read_text())
        self.p.update(prompt="private-test", seed=7)

    def test_workflow(self):
        graph = server.workflow(self.p)
        self.assertEqual(graph["4"]["inputs"]["text"], self.p["prompt"])
        self.assertEqual(graph["7"]["inputs"]["seed"], 7)
        self.assertEqual(graph["1"]["inputs"]["unet_name"], "anima-aesthetic-v1.1.safetensors")
        self.assertEqual(graph["10"]["inputs"]["shift"], 3)
        self.assertEqual(graph["9"]["inputs"]["images"], ["8", 0])
        for node in graph.values():
            for value in node["inputs"].values():
                if isinstance(value, list):
                    self.assertIn(value[0], graph)

    @patch("bridge.modal.Cls.from_name")
    def test_model_switch(self, lookup):
        params = dict(self.p, unetName="custom.safetensors", scheduler="sgm_uniform", shift=2.75,
                      sampler="euler", steps=23, cfg=5.5)
        spawn = lookup.return_value.with_options.return_value.return_value.generate.spawn
        spawn.return_value.object_id = "fc-test"
        spawn.return_value.get.return_value = (b"png", "read", None)
        self.assertEqual(bridge.call("id", params)[0], b"png")
        graph = server.workflow(spawn.call_args.args[1], **spawn.call_args.kwargs)
        self.assertEqual(graph["1"]["inputs"]["unet_name"], params["unetName"])
        self.assertEqual(graph["10"], {"class_type": "ModelSamplingAuraFlow",
                                       "inputs": {"model": ["1", 0], "shift": 2.75}})
        inputs = graph["7"]["inputs"]
        self.assertEqual(inputs["model"], ["10", 0])
        self.assertEqual(inputs["sampler_name"], "euler")
        for key in ("scheduler", "steps", "cfg", "seed"):
            self.assertEqual(inputs[key], params[key])

    def test_invalid_model_inputs(self):
        for name in ("../x.safetensors", r"..\x.safetensors", "C:x.safetensors", "/x.safetensors",
                     "x\0.safetensors", "x.ckpt", None):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "model filename"):
                server.workflow(self.p, name)
        for shift in (0, -1, 101, float("nan"), float("inf"), True, "3", None):
            with self.subTest(shift=shift), self.assertRaisesRegex(ValueError, "shift"):
                server.workflow(dict(self.p, shift=shift))
        with self.assertRaisesRegex(ValueError, "Unsupported scheduler"):
            server.workflow(dict(self.p, scheduler="unknown"))

    def test_workflow_sampler(self):
        self.p.pop("sampler")
        self.assertEqual(server.workflow(self.p)["7"]["inputs"]["sampler_name"], "euler_ancestral")
        for sampler in ("euler_ancestral", "euler", "dpmpp_2m", "er_sde"):
            with self.subTest(sampler=sampler):
                inputs = server.workflow({**self.p, "sampler": sampler})["7"]["inputs"]
                self.assertEqual(inputs["sampler_name"], sampler)
                self.assertEqual(inputs["scheduler"], "simple")
        with self.assertRaisesRegex(ValueError, "Unsupported sampler"):
            server.workflow({**self.p, "sampler": "unsupported"})

    @patch("bridge.modal.Cls.from_name")
    def test_bridge(self, lookup):
        self.p.pop("keepWarmSeconds")
        spawn = lookup.return_value.return_value.generate.spawn
        pending = spawn.return_value
        pending.object_id = "fc-test"
        pending.get.return_value = (b"png", "read", None)
        self.assertEqual(bridge.call("id", self.p)[0], b"png")
        spawn.assert_called_once_with("id", self.p)
        lookup.return_value.with_options.assert_not_called()
        pending.get.side_effect = TimeoutError("private-test")
        self.assertEqual(bridge.call("id", self.p, wait=1),
                         (None, "remote", "WaitTimeoutCancelRequested"))
        pending.cancel.assert_called_once_with()

    @patch("bridge.modal.Cls.from_name")
    def test_gpu_override(self, lookup):
        self.p.pop("keepWarmSeconds")
        spawn = lookup.return_value.with_options.return_value.return_value.generate.spawn
        spawn.return_value.object_id = "fc-a10"
        spawn.return_value.get.return_value = (b"png", "read", None)
        self.assertEqual(bridge.call("id", self.p, gpu="A10", control=lambda: b"")[0], b"png")
        lookup.return_value.with_options.assert_called_once_with(gpu="A10")
        spawn.assert_called_once_with("id", self.p)

    @patch("bridge.modal.Cls.from_name")
    def test_keep_warm(self, lookup):
        spawn = lookup.return_value.with_options.return_value.return_value.generate.spawn
        spawn.return_value.object_id = "fc-test"
        spawn.return_value.get.return_value = (b"png", "read", None)
        for gpu, seconds in [("Default", 2), ("A10", 73), ("L4", 3600)]:
            self.p["keepWarmSeconds"] = seconds
            self.assertEqual(bridge.call("id", self.p, gpu=gpu)[0], b"png")
            options = {"scaledown_window": seconds}
            if gpu != "Default":
                options["gpu"] = gpu
            lookup.return_value.with_options.assert_called_with(**options)
            self.assertNotIn("keepWarmSeconds", spawn.call_args.args[1])
        for seconds in (1, 3601, 2.5):
            self.p["keepWarmSeconds"] = seconds
            self.assertEqual(bridge.call("id", self.p)[1], "input")
        self.assertEqual(spawn.call_count, 3)

    @patch("bridge.modal.Cls.from_name")
    def test_studio_cache_reuses_hydration_and_does_not_cache_errors(self, lookup):
        cache = bridge.StudioCache()
        base = lookup.return_value
        base.hydrate.side_effect = [bridge.NotFoundError("missing"), None]
        with patch("bridge.diagnose_lookup", return_value="AppNotFound"):
            self.assertEqual(bridge.call("r0", self.p, gpu="L40S", cache=cache), (None, "lookup", "AppNotFound"))
        configured = base.with_options.return_value
        spawn = configured.return_value.generate.spawn
        spawn.return_value.object_id = "fc-cached"
        spawn.return_value.get.return_value = (b"png", "read", None)
        self.assertEqual(bridge.call("r1", self.p, gpu="L40S", cache=cache)[0], b"png")
        self.assertEqual(bridge.call("r2", self.p, gpu="L40S", cache=cache)[0], b"png")
        self.assertEqual(base.hydrate.call_count, 2)
        base.with_options.assert_called_once_with(scaledown_window=15, gpu="L40S")
        self.assertEqual(spawn.call_count, 2)

    @patch("bridge.time.sleep")
    def test_manual_cancel(self, sleep):
        for observed, expected in [("fc-own", "Terminated"), ("fc-other", "Unconfirmed")]:
            pending = Mock(object_id="fc-own")
            done = Event()
            pending.get.side_effect = lambda timeout: done.wait(timeout)
            pending.get_call_graph.return_value = [
                Mock(function_call_id=observed, status=bridge.InputStatus.TERMINATED)]
            try:
                self.assertEqual(bridge.wait_for_result(pending, 5, lambda: b"C"), (None, "cancel", expected))
                pending.cancel.assert_called_once_with()
            finally:
                done.set()

        pending_term = Mock(object_id="fc-term")
        done_term = Event()
        pending_term.get.side_effect = lambda timeout: done_term.wait(timeout)
        pending_term.get_call_graph.return_value = [
            Mock(function_call_id="fc-term", status=bridge.InputStatus.TERMINATED)]
        try:
            self.assertEqual(bridge.wait_for_result(pending_term, 5, lambda: b"T"), (None, "cancel", "Terminated"))
            pending_term.cancel.assert_called_once_with(terminate_containers=True)
        finally:
            done_term.set()

    def test_bridge_pipe(self):
        # 実際の入口と標準入出力を使い、Modal 呼び出しだけを置き換える。
        code = """
import runpy, sys, time
from unittest.mock import Mock, patch
from modal.types import InputStatus
with patch('modal.Cls.from_name') as lookup:
    pending = lookup.return_value.return_value.generate.spawn.return_value
    pending.object_id = 'fc-own'
    pending.get_call_graph.return_value = [Mock(function_call_id='fc-own', status=InputStatus.TERMINATED)]
    def result(timeout):
        if sys.argv[1] == 'cancel':
            time.sleep(3)
        return b'png', 'read', None
    pending.get.side_effect = result
    runpy.run_path('bridge.py', run_name='__main__')
"""
        for mode, data, expected, exit_code in [
            ("cancel", b"{}\nC", b"cancel:Terminated", 1),
            ("normal", b"{}\n", b"png", 0),
        ]:
            with subprocess.Popen([sys.executable, "-c", code, mode, "Default"],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
                try:
                    proc.stdin.write(data)
                    proc.stdin.flush()
                    self.assertEqual(proc.wait(timeout=10), exit_code)
                    self.assertEqual(proc.stdout.read(), expected)
                finally:
                    if proc.poll() is None:
                        proc.kill()

    def test_bridge_worker_reuse_cancel_and_stale_cancel(self):
        code = """
import runpy, sys, threading, time
from unittest.mock import Mock, patch
from modal.types import InputStatus
count = 0
with patch('modal.Cls.from_name') as lookup:
    base = lookup.return_value
    def spawn(rid, params):
        global count
        if rid == 'r_queued':
            raise AssertionError('queued cancelled request must not be spawned')
        count += 1
        pending = Mock(object_id=f'fc-w{count}')
        ev = threading.Event()
        if rid == 'r2':
            def do_cancel(**kwargs):
                pending.terminated_flag = kwargs.get('terminate_containers', False)
                ev.set()
            pending.cancel.side_effect = do_cancel
            pending.get.side_effect = lambda timeout: ev.wait(timeout)
            pending.get_call_graph.return_value = [Mock(function_call_id=pending.object_id, status=InputStatus.TERMINATED)]
        elif rid == 'r3':
            def do_cancel_keep():
                ev.set()
            pending.cancel.side_effect = do_cancel_keep
            pending.get.side_effect = lambda timeout: ev.wait(timeout)
            pending.get_call_graph.return_value = [Mock(function_call_id=pending.object_id, status=InputStatus.TERMINATED)]
        elif rid == 'r_slow':
            def slow_result(timeout):
                time.sleep(0.2)
                return b'PNGslow', 'read', None
            pending.get.side_effect = slow_result
        else:
            pending.get.return_value = (b'PNG' + rid.encode('ascii'), 'read', None)
        return pending
    base.with_options.return_value.return_value.generate.spawn.side_effect = spawn
    sys.argv = ['bridge.py', '--worker']
    runpy.run_path('bridge.py', run_name='__main__')
"""
        with subprocess.Popen([sys.executable, "-c", code],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
            try:
                def send(obj):
                    proc.stdin.write((json.dumps(obj) + "\n").encode("ascii"))
                    proc.stdin.flush()

                def read_event():
                    line = proc.stdout.readline()
                    self.assertTrue(line, "unexpected EOF from worker")
                    return json.loads(line)

                params = {"prompt": "p", "negative": "", "width": 1024, "height": 1024,
                          "seed": 1, "steps": 1, "cfg": 1, "sampler": "euler", "keepWarmSeconds": 15}
                send({"cmd": "generate", "requestId": "r1", "gpu": "L40S", "params": params})
                self.assertEqual(read_event(), {"event": "call", "requestId": "r1", "callId": "fc-w1"})
                res1 = read_event()
                self.assertEqual(res1, {"event": "result", "requestId": "r1", "size": 5})
                self.assertEqual(proc.stdout.read(5), b"PNGr1")

                # r2: terminateContainers=True
                send({"cmd": "generate", "requestId": "r2", "gpu": "L40S", "params": params})
                self.assertEqual(read_event(), {"event": "call", "requestId": "r2", "callId": "fc-w2"})
                send({"cmd": "cancel", "requestId": "r2", "terminateContainers": True})
                self.assertEqual(read_event(), {"event": "error", "requestId": "r2", "code": "cancel:Terminated"})

                # r3: terminateContainers=False + ignore stale cancel for r1
                send({"cmd": "generate", "requestId": "r3", "gpu": "L40S", "params": params})
                self.assertEqual(read_event(), {"event": "call", "requestId": "r3", "callId": "fc-w3"})
                send({"cmd": "cancel", "requestId": "r1", "terminateContainers": True})
                send({"cmd": "cancel", "requestId": "r3", "terminateContainers": False})
                self.assertEqual(read_event(), {"event": "error", "requestId": "r3", "code": "cancel:Terminated"})

                # r4: worker remains healthy and serves next image
                send({"cmd": "generate", "requestId": "r4", "gpu": "L40S", "params": params})
                self.assertEqual(read_event(), {"event": "call", "requestId": "r4", "callId": "fc-w4"})
                self.assertEqual(read_event(), {"event": "result", "requestId": "r4", "size": 5})
                self.assertEqual(proc.stdout.read(5), b"PNGr4")

                # r_slow + queued r_queued cancelled while r_slow is active: cancellation must survive r_slow's finally
                send({"cmd": "generate", "requestId": "r_slow", "gpu": "L40S", "params": params})
                self.assertEqual(read_event(), {"event": "call", "requestId": "r_slow", "callId": "fc-w5"})
                send({"cmd": "generate", "requestId": "r_queued", "gpu": "L40S", "params": params})
                send({"cmd": "cancel", "requestId": "r_queued", "terminateContainers": False})
                self.assertEqual(read_event(), {"event": "result", "requestId": "r_slow", "size": 7})
                self.assertEqual(proc.stdout.read(7), b"PNGslow")
                self.assertEqual(read_event(), {"event": "error", "requestId": "r_queued", "code": "cancel:Terminated"})

                proc.stdin.close()
                self.assertEqual(proc.wait(timeout=10), 0)
            finally:
                if proc.poll() is None:
                    proc.kill()

    @patch("bridge.modal.App.lookup")
    @patch("bridge.Environment.from_name")
    @patch("bridge.modal.Cls.from_name")
    def test_bridge_lookup_diagnostics(self, cls, environment, app):
        cls.return_value.hydrate.side_effect = bridge.NotFoundError("private-lookup-message")
        with patch.dict("os.environ", {"ANIMA_MODAL_APP": "test-app", "ANIMA_MODAL_ENVIRONMENT": "test-env"}):
            environment.return_value.hydrate.side_effect = bridge.NotFoundError("private-environment-message")
            self.assertEqual(bridge.call("id", self.p), (None, "lookup", "EnvironmentNotFound"))
            app.assert_not_called()
            environment.return_value.hydrate.side_effect = None
            app.side_effect = bridge.NotFoundError("private-app-message")
            self.assertEqual(bridge.call("id", self.p), (None, "lookup", "AppNotFound"))
            cls.assert_called_with("test-app", "Studio", environment_name="test-env")
            environment.assert_called_with("test-env")
            app.assert_called_with("test-app", environment_name="test-env", create_if_missing=False)
            app.side_effect = None
            self.assertEqual(bridge.call("id", self.p), (None, "lookup", "StudioLookupNotFound.AppExists"))
            app.side_effect = ConnectionError("private-app-message")
            self.assertEqual(bridge.call("id", self.p), (None, "lookup", "StudioLookupNotFound.AppCheckConnectionError"))
            cls.return_value.assert_not_called()

    def test_startup_trace(self):
        trace = server.StartupTrace(BytesIO(
            b'  File "/comfy/main.py", line 37, in <module>\n'
            b'    private-test\n'
            b"ModuleNotFoundError: No module named 'comfy_extra'\n"))
        trace.thread.join(timeout=1)
        self.assertEqual(trace.details(), {"site": "main.py:37", "exception": "ModuleNotFoundError",
                                          "hint": "MissingModule.comfy_extra"})

    @patch("server.time.sleep")
    @patch("builtins.print")
    @patch("server.api")
    @patch("server.subprocess.Popen")
    @patch("server.StartupTrace")
    @patch.object(Path, "mkdir")
    @patch.object(Path, "is_symlink", return_value=False)
    @patch.object(Path, "symlink_to")
    @patch("server.modal.is_local", return_value=False)
    def test_local_method(self, local, link, is_link, mkdir, trace, popen, api, log, sleep):
        self.assertEqual(server.STARTUP_POLL_SECONDS, 0.2)
        self.assertEqual(server.HISTORY_POLL_SECONDS, 0.1)
        studio = server.Studio()
        rid = "a" * 32
        popen.return_value.poll.return_value = None
        result = {"status": {"status_str": "success"},
                  "outputs": {"9": {"images": [{"filename": "a.png"}]}}}
        api.side_effect = [server.URLError("booting"), {}, {"prompt_id": "job"}, {}, {"job": result}]
        with patch.object(Path, "read_bytes", return_value=b"png"), patch.object(Path, "unlink"):
            self.assertEqual(studio.generate.local(rid, {**self.p, "sampler": "er_sde", "shift": 2.5},
                                                   unet_name="another.safetensors")[0], b"png")
        self.assertEqual([c.args[0] for c in sleep.call_args_list], [0.2, 0.1])
        graph = api.call_args_list[2].args[1]["prompt"]
        self.assertEqual(graph["1"]["inputs"]["unet_name"], "another.safetensors")
        self.assertEqual(graph["7"]["inputs"]["sampler_name"], "er_sde")
        self.assertEqual(graph["10"]["inputs"]["shift"], 2.5)
        self.assertIn("--disable-all-custom-nodes", popen.call_args.args[0])
        result["status"] = {"status_str": "error", "messages": [
            ["execution_error", {"exception_type": "OutOfMemoryError", "node_id": "7",
                                 "exception_message": "private-test"}]]}
        api.side_effect = [{}, {"prompt_id": "job"}, {"job": result}]
        self.assertEqual(studio.generate.local(rid, self.p)[1:], ("execute", "node7.OutOfMemoryError"))
        api.side_effect = [{}, HTTPError("", 400, "private-test", {}, None)]
        self.assertEqual(studio.generate.local(rid, self.p)[1:], ("submit", "HTTP400"))
        self.assertNotIn("private-test", str(log.call_args_list))
        events = [json.loads(x.args[0]) for x in log.call_args_list]
        self.assertIn(("history", "start"), [(x["stage"], x["event"]) for x in events])
        self.assertTrue(all(x["id"] == rid for x in events))
