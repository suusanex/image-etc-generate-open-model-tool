import json
from pathlib import Path
import unittest
from unittest.mock import patch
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
        self.assertEqual(graph["9"]["inputs"]["images"], ["8", 0])
        for node in graph.values():
            for value in node["inputs"].values():
                if isinstance(value, list):
                    self.assertIn(value[0], graph)

    @patch("bridge.modal.Cls.from_name")
    def test_bridge(self, lookup):
        remote = lookup.return_value.return_value.generate.remote
        remote.return_value = (b"png", "read", None)
        self.assertEqual(bridge.call("id", self.p)[0], b"png")
        remote.assert_called_once_with("id", self.p)
        remote.side_effect = TimeoutError("private-test")
        self.assertEqual(bridge.call("id", self.p), (None, "remote", "TimeoutError"))

    @patch("builtins.print")
    @patch("server.api")
    @patch("server.subprocess.Popen")
    @patch.object(Path, "mkdir")
    @patch.object(Path, "symlink_to")
    @patch("server.modal.is_local", return_value=False)
    def test_local_method(self, local, link, mkdir, popen, api, log):
        studio = server.Studio()
        popen.return_value.poll.return_value = None
        result = {"status": {"status_str": "success"},
                  "outputs": {"9": {"images": [{"filename": "a.png"}]}}}
        api.side_effect = [{}, {"prompt_id": "job"}, {"job": result}]
        with patch.object(Path, "read_bytes", return_value=b"png"), patch.object(Path, "unlink"):
            self.assertEqual(studio.generate.local("id", self.p)[0], b"png")
        result["status"] = {"status_str": "error", "messages": [
            ["execution_error", {"exception_type": "OutOfMemoryError", "node_id": "7",
                                 "exception_message": "private-test"}]]}
        api.side_effect = [{}, {"prompt_id": "job"}, {"job": result}]
        self.assertEqual(studio.generate.local("id", self.p)[1:], ("execute", "node7.OutOfMemoryError"))
        api.side_effect = [{}, HTTPError("", 400, "private-test", {}, None)]
        self.assertEqual(studio.generate.local("id", self.p)[1:], ("submit", "HTTP400"))
        self.assertNotIn("private-test", str(log.call_args_list))
