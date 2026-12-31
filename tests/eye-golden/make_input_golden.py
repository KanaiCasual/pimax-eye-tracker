"""Golden data for the app's eye-tracking input slice (tests/AppTests/EyeInputTests.cs).

Run with the Dream Air Eye Tracking venv (onnxruntime, opencv, numpy, torch):

    <DreamAirEyeTracking>\\build-tools\\venv\\Scripts\\python.exe tests\\eye-golden\\make_input_golden.py
        --original <DreamAirEyeTracking> [--session 2026-12-11_23-22-45]

Writes the tiny networks to tests/AppTests/eye-input-golden/ and everything made from recorded frames to tests/private/:
  frames.bin, frames.csv   16 recorded JPEGs (8 left/right pairs across the session's phases)
  gray.bin.gz              cv2.imdecode(IMREAD_GRAYSCALE) of each, concatenated
  u8.bin.gz                prep_u8 (INTER_AREA to 112, right eye mirrored) of each
  norm.csv                 normalize's float32 mean and std per frame (hex bits)
  resize.csv, resize.bin.gz  cv2.resize(INTER_AREA) of seeded noise images at other sizes
  tiny_a/, tiny_b/         small networks with the EyeNet ONNX contract (export() of train.py)
  ort_tiny_a.json, ort_tiny_b.json, ort_user.json   raw ORT outputs per pair (batch 2) and for the first left frame (batch 1)
"""
import argparse
import csv
import gzip
import hashlib
import json
import shutil
import struct
import sys
from pathlib import Path

import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("--original", required=True, help="a copy of Dream Air Eye Tracking")
ap.add_argument("--session", default="2026-12-11_23-22-45")
args = ap.parse_args()
original = Path(args.original)
sys.path.insert(0, str(original))

import cv2  # noqa: E402
import onnxruntime as ort  # noqa: E402
import torch  # noqa: E402
import torch.nn as nn  # noqa: E402
from eyetrack.dataset import prep_u8, to_input, normalize  # noqa: E402
from eyetrack.mjpeg import decode_gray  # noqa: E402
from eyetrack.train import EyeNet, export  # noqa: E402

out = Path(__file__).resolve().parents[2] / "tests" / "AppTests" / "eye-input-golden"
if out.exists():
    shutil.rmtree(out)
out.mkdir(parents=True)
private = Path(__file__).resolve().parents[1] / "private"  # pictures of real eyes: never committed
private.mkdir(exist_ok=True)

# ---------------------------------------------------------------- frames: one pair from each of 8 phases
session = original / "App" / "data" / "sessions" / args.session
rows = list(csv.DictReader(open(session / "labels.csv", newline="")))
want = ["grid", "pursuit", "closed", "wink_left", "squint", "wide", "slow_blink", "grid_check"]
pairs = []
for phase in want:
    cand = [i for i in range(len(rows) - 1) if rows[i]["phase"] == phase and rows[i]["settle"] == "0"
            and rows[i]["eye"] == "left" and rows[i + 1]["eye"] == "right"]
    i = cand[len(cand) // 2]
    pairs.append((rows[i], rows[i + 1]))

bins = {e: open(session / f"{e}.bin", "rb").read() for e in ("left", "right")}
jpegs = []
with open(private / "frames.bin", "wb") as fb, open(private / "frames.csv", "w", newline="") as fc:
    w = csv.writer(fc)
    w.writerow(["index", "eye", "phase", "offset", "length", "width", "height"])
    off = 0
    for pl, pr in pairs:
        for r in (pl, pr):
            o, n = int(r["byte_offset"]), int(r["byte_len"])
            j = bins[r["eye"]][o:o + n]
            g = decode_gray(j)
            w.writerow([len(jpegs), r["eye"], r["phase"], off, n, g.shape[1], g.shape[0]])
            fb.write(j)
            off += n
            jpegs.append((r["eye"], j, g))

with gzip.open(private / "gray.bin.gz", "wb") as f:
    for _, _, g in jpegs:
        f.write(np.ascontiguousarray(g).tobytes())
u8s = [prep_u8(g, e, 112) for e, _, g in jpegs]
with gzip.open(private / "u8.bin.gz", "wb") as f:
    for u in u8s:
        f.write(u.tobytes())

with open(private / "norm.csv", "w", newline="") as f:
    w = csv.writer(f)
    w.writerow(["index", "mean_bits", "std_bits", "x0_bits", "xlast_bits"])
    for i, u in enumerate(u8s):
        x = u[None].astype(np.float32)
        m = x.mean(axis=(1, 2), keepdims=True)
        s = x.std(axis=(1, 2), keepdims=True)
        n = normalize(u[None])
        bits = lambda v: "%08x" % struct.unpack("<I", struct.pack("<f", float(v)))[0]
        w.writerow([i, bits(m.ravel()[0]), bits(s.ravel()[0]), bits(n.ravel()[0]), bits(n.ravel()[-1])])

# ---------------------------------------------------------------- resize at other sizes
rng = np.random.default_rng(7)
cases = [(200, 200, 112, 112), (224, 224, 112, 112), (336, 336, 112, 112), (160, 120, 112, 112), (400, 400, 112, 112),
         (300, 220, 112, 112), (113, 97, 112, 112), (64, 64, 112, 112), (250, 180, 96, 96), (200, 200, 64, 64)]
with open(private / "resize.csv", "w", newline="") as fc, gzip.open(private / "resize.bin.gz", "wb") as fb:
    w = csv.writer(fc)
    w.writerow(["sw", "sh", "dw", "dh"])
    for sw, sh, dw, dh in cases:
        # smooth content plus noise: a real image's statistics and the hard cases of rounding
        base = cv2.resize(jpegs[0][2], (sw, sh), interpolation=cv2.INTER_LINEAR).astype(np.int16)
        src = np.clip(base + rng.integers(-40, 41, (sh, sw)), 0, 255).astype(np.uint8)
        dst = cv2.resize(src, (dw, dh), interpolation=cv2.INTER_AREA)
        w.writerow([sw, sh, dw, dh])
        fb.write(src.tobytes())
        fb.write(dst.tobytes())


# ---------------------------------------------------------------- small networks with the EyeNet contract
def tiny(seed, err):
    torch.manual_seed(seed)
    m = EyeNet(width=4, size=112)
    # EyeNet's 32-channel squeeze and 256-wide head would make a 1.6 MB file; same operators, smaller sizes
    m.pool = nn.Sequential(nn.Conv2d(24, 4, 1, bias=False), nn.BatchNorm2d(4), nn.SiLU(inplace=True))
    m.fc = nn.Sequential(nn.Flatten(), nn.Linear(4 * 7 * 7, 32), nn.SiLU(inplace=True), nn.Dropout(0.1))
    m.gaze = nn.Linear(32, 4)
    m.lids = nn.Linear(32, 5)
    for mod in m.modules():
        if isinstance(mod, nn.BatchNorm2d):
            mod.running_mean.uniform_(-0.2, 0.2)
            mod.running_var.uniform_(0.5, 1.5)
            mod.weight.data.uniform_(0.5, 1.5)
            mod.bias.data.uniform_(-0.2, 0.2)
    with torch.no_grad():
        m.gaze.weight.mul_(4.0)
        if seed == 2:
            m.gaze.bias[0] += 3.6  # yaw near 72°: Predictor drops such eyes as not seen
    d = out / f"tiny_{'ab'[seed - 1]}"
    export(m, d, 112, {"gaze_err_deg": err}, {"train_images": 0}, "cpu")
    return d


def session_for(d):
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 2
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    return ort.InferenceSession(str(d / "model.onnx"), opts, providers=["CPUExecutionProvider"])


def dump(sess, path, model=None):
    res = {"outputs": [o.name for o in sess.get_outputs()], "pairs": [], "single_left": None,
           "model_sha256": hashlib.sha256(model.read_bytes()).hexdigest() if model else None}
    for k in range(0, len(u8s), 2):
        x = to_input(np.stack([u8s[k], u8s[k + 1]]), [0.0, 1.0])
        r = sess.run(None, {"input": x})
        res["pairs"].append([a.astype(np.float64).ravel().tolist() for a in r])
    r = sess.run(None, {"input": to_input(u8s[0][None], [0.0])})
    res["single_left"] = [a.astype(np.float64).ravel().tolist() for a in r]
    Path(path).write_text(json.dumps(res, indent=1), encoding="utf-8")


dump(session_for(tiny(1, 5.0)), private / "ort_tiny_a.json")
dump(session_for(tiny(2, 6.0)), private / "ort_tiny_b.json")
user = original / "App" / "models"
if (user / "model.onnx").exists():
    dump(session_for(user), private / "ort_user.json", user / "model.onnx")
print("ORT", ort.__version__, "OpenCV", cv2.__version__, "numpy", np.__version__, "->", out)
