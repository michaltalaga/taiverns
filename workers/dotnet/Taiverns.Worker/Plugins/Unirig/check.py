# The check of a build of UniRig, before any job runs on it (UnirigPlugin): loads what UniRig's steps load, as they load it
# on a GPU, so that a package that is missing, or doesn't load on this system, fails the check and not a job.
#
#     python check.py <UniRig's run.py> <the steps' modules, with commas between> <the task of each model>...
#
# run in a folder made as a job's is. It runs run.py as far as its definitions, imports the steps' modules and the packages
# UniRig imports only once it needs them, and makes each model as run.py makes it, on the CPU and without its weights: some
# libraries load parts of theirs only then. It says how far it got, and last PyTorch's version, CUDA's, and the GPUs PyTorch
# finds; then it ends at once, without Python's shutdown: what it checks is what loads, and no step loads all of it together.
import importlib
import json
import os
import runpy
import sys

import torch

LATER = ["bpy", "bpy_extras", "mathutils", "PIL", "open3d", "flash_attn", "spconv.pytorch", "torch_scatter", "torch_cluster"]

gpus = [torch.cuda.get_device_name(i) for i in range(torch.cuda.device_count())]
# Libraries load some of their parts only where CUDA is: transformers loads flash-attn's Triton kernels once it makes a model
# whose attention is flash-attn's. Where there is no GPU, as in CI, they load them all the same.
torch.cuda.is_available = lambda: True

run_py, modules, tasks = sys.argv[1], sys.argv[2].split(","), sys.argv[3:]
run = runpy.run_path(run_py, run_name="taiverns_check")
for module in modules + LATER:
    importlib.import_module(module)
print("taiverns-check: UniRig's modules and packages loaded")

load = run["load"]
for path in tasks:
    task = load("task", path)
    tokenizer = None
    if task.components.get("tokenizer") is not None:
        settings = load("tokenizer", os.path.join("configs/tokenizer", task.components.tokenizer))
        tokenizer = run["get_tokenizer"](config=run["TokenizerConfig"].parse(config=settings))
    model = run["get_model"](tokenizer=tokenizer, **load("model", os.path.join("configs/model", task.components.model)))
    print(f"taiverns-check: made {type(model).__name__}")
    del model

print("taiverns-probe " + json.dumps({"torch": torch.__version__, "cuda": torch.version.cuda, "gpus": gpus}))
sys.stdout.flush()
sys.stderr.flush()
os._exit(0)
