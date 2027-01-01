import json
import os
from pathlib import Path
import re
import subprocess
from threading import Thread
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

import modal

app = modal.App("anima-studio")
volume = modal.Volume.from_name("anima-weights", create_if_missing=True)
mount = {"/weights": volume}
commit = "63e5bf594339f676b4b15e072529873e3448409e"
revision = "f973fc41ec7545364ac9776c2440285f43ff2a30"
unet = "anima-aesthetic-v1.1.safetensors"
clip = "qwen_3_06b_base.safetensors"
vae = "qwen_image_vae.safetensors"
STARTUP_POLL_SECONDS = 0.2
HISTORY_POLL_SECONDS = 0.1
base = modal.Image.debian_slim(python_version="3.12")


@app.function(image=base.pip_install("huggingface_hub"), volumes=mount, timeout=1800)
def prepare():
    from huggingface_hub import hf_hub_download

    for folder, name in [("diffusion_models", unet), ("text_encoders", clip), ("vae", vae)]:
        hf_hub_download("circlestone-labs/Anima", f"split_files/{folder}/{name}",
                        revision=revision, local_dir="/weights")
    volume.commit()


image = (base.apt_install("git", "libgl1", "libglib2.0-0")
         .run_commands("git init /comfy && cd /comfy && "
                       f"git fetch --depth=1 https://github.com/Comfy-Org/ComfyUI.git {commit} && "
                       "git checkout FETCH_HEAD",
                       "pip install -r /comfy/requirements.txt"))


def workflow(p, unet_name=unet):
    if (not isinstance(unet_name, str) or len(unet_name) <= len(".safetensors") or
            not unet_name.lower().endswith(".safetensors") or re.search(r"[/\\:\x00-\x1f\x7f-\x9f]", unet_name)):
        raise ValueError("Invalid model filename")
    sampler = p.get("sampler", "euler_ancestral")
    if sampler not in ("euler_ancestral", "euler", "dpmpp_2m", "er_sde"):
        raise ValueError("Unsupported sampler")
    scheduler = p.get("scheduler", "simple")
    if scheduler not in ("simple", "sgm_uniform", "karras", "exponential", "normal", "beta", "ddim_uniform"):
        raise ValueError("Unsupported scheduler")
    shift = p.get("shift", 3)
    if type(shift) not in (int, float) or not 0 < shift <= 100:
        raise ValueError("Invalid shift")

    def node(kind, **inputs):
        return {"class_type": kind, "inputs": inputs}

    return {
        "1": node("UNETLoader", unet_name=unet_name, weight_dtype="default"),
        "2": node("CLIPLoader", clip_name=clip, type="stable_diffusion"),
        "3": node("VAELoader", vae_name=vae),
        "4": node("CLIPTextEncode", clip=["2", 0], text=p["prompt"]),
        "5": node("CLIPTextEncode", clip=["2", 0], text=p["negative"]),
        "6": node("EmptyLatentImage", width=p["width"], height=p["height"], batch_size=1),
        "10": node("ModelSamplingAuraFlow", model=["1", 0], shift=shift),
        "7": node("KSampler", model=["10", 0], positive=["4", 0], negative=["5", 0],
                  latent_image=["6", 0], seed=p["seed"], steps=p["steps"], cfg=p["cfg"],
                  sampler_name=sampler, scheduler=scheduler, denoise=1.0),
        "8": node("VAEDecode", samples=["7", 0], vae=["3", 0]),
        "9": node("SaveImage", images=["8", 0], filename_prefix="result"),
    }


def api(path, body=None):
    request = Request("http://127.0.0.1:8188/" + path,
                      None if body is None else json.dumps(body).encode(),
                      {"Content-Type": "application/json"})
    with urlopen(request, timeout=15) as response:
        return json.load(response)


def failure(error):
    if isinstance(error, HTTPError):
        return f"HTTP{error.code}"
    if isinstance(error, URLError):
        return type(error.reason).__name__
    return type(error).__name__


def execution_error(status):
    for kind, data in status.get("messages", []):
        if kind == "execution_error":
            node = str(data.get("node_id"))
            name = str(data.get("exception_type"))
            if re.fullmatch(r"[1-9]|10", node) and re.fullmatch(r"[\w.]{1,96}", name, re.ASCII):
                return f"node{node}.{name}"
    return "ExecutionFailed"


class StartupTrace:
    def __init__(self, stream):
        self.ready = False
        self.site = None
        self.exception = None
        self.hint = None
        self.thread = Thread(target=self.drain, args=(stream,), daemon=True)
        self.thread.start()

    def drain(self, stream):
        # 生ログは保存せず、起動中のトレースから診断用の短い識別子だけ拾う。
        with stream:
            while line := stream.readline(4096):
                if self.ready:
                    continue
                text = line.decode("utf-8", errors="replace").strip()
                if match := re.fullmatch(r'File "/comfy/([A-Za-z0-9_./-]+\.py)", line ([0-9]+)(?:, in .*?)?', text):
                    self.site = f"{match[1]}:{match[2]}"
                if match := re.match(r"^([A-Za-z_][A-Za-z0-9_.]*(?:Error|Exception)):", text):
                    self.exception = match[1][:96]
                if match := re.fullmatch(r"ModuleNotFoundError: No module named '([A-Za-z_][A-Za-z0-9_.]{0,95})'", text):
                    self.hint = f"MissingModule.{match[1]}"
                if "unrecognized arguments:" in text:
                    self.hint = "UnrecognizedArguments"
                if "CUDA out of memory" in text:
                    self.hint = "CudaOutOfMemory"

    def details(self):
        return {k: v for k, v in (("site", self.site), ("exception", self.exception),
                                 ("hint", self.hint)) if v is not None}


@app.cls(image=image, volumes=mount, gpu=os.getenv("ANIMA_DEPLOY_GPU") or "L4", max_containers=1,
         scaledown_window=15, timeout=600)
class Studio:
    process = None

    @modal.method()
    def generate(self, request_id, params, unet_name=unet):
        start = time.monotonic()
        stage = "setup"
        problem = None
        details = {}

        def log(event):
            print(json.dumps(dict(id=rid, event=event, stage=stage, error=problem,
                                  seconds=round(time.monotonic() - start, 2), **details)), flush=True)

        def enter(next_stage):
            nonlocal stage
            stage = next_stage
            log("start")

        rid = request_id if re.fullmatch(r"[a-f0-9]{32}", request_id) else "invalid"
        enter("setup")
        try:
            if rid == "invalid":
                raise ValueError()
            graph = workflow(params, unet_name)
            if modal.is_local():
                raise RuntimeError("ComfyUI requires the deployed Modal container")
            if self.process is None or self.process.poll() is not None:
                Path("/data").mkdir(exist_ok=True)
                models = Path("/data/models")
                if not models.is_symlink():
                    models.symlink_to("/weights/split_files")
                enter("startup")
                # 標準ノードだけを使い、作業ディレクトリ側のカスタムノードは読み込まない。
                self.process = subprocess.Popen(
                    ["python", "main.py", "--base-directory", "/data", "--disable-metadata",
                     "--disable-all-custom-nodes", "--listen", "127.0.0.1"], cwd="/comfy",
                    stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
                self.trace = StartupTrace(self.process.stderr)
            else:
                enter("startup")
            while True:
                if self.process.poll() is not None:
                    problem = f"Exit{self.process.returncode}"
                    self.trace.thread.join(timeout=1)
                    details = self.trace.details()
                    return None, stage, problem
                try:
                    api("system_stats")
                    break
                except URLError:
                    if time.monotonic() - start > 120:
                        details = self.trace.details()
                        raise
                    time.sleep(STARTUP_POLL_SECONDS)
            self.trace.ready = True
            enter("submit")
            graph["9"]["inputs"]["filename_prefix"] = "result_" + request_id
            job = api("prompt", {"prompt": graph})["prompt_id"]
            enter("history")
            while not (record := api("history/" + job).get(job)):
                if self.process.poll() is not None:
                    problem = f"Exit{self.process.returncode}"
                    return None, stage, problem
                time.sleep(HISTORY_POLL_SECONDS)
            if record["status"]["status_str"] != "success":
                problem = execution_error(record["status"])
                stage = "execute"
                return None, stage, problem
            enter("read")
            path = Path("/data/output") / record["outputs"]["9"]["images"][0]["filename"]
            png = path.read_bytes()
            path.unlink()
            return png, stage, None
        except Exception as error:
            problem = failure(error)
            return None, stage, problem
        finally:
            log("finish")
