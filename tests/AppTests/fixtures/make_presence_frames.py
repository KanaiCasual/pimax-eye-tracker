"""Makes presence_frames.json.gz for AppTests' EyePresence group: the hardest on-head frames of the user's newest full
recording for the presence detector (app/Eye/EyeSlip.cs EyePresence), so a change that lets closed eyes, blinks, winks,
squints or a far sideways look count as "nobody there" fails a test.

- reference: each eye's slip reference from the installed model_meta.json (slip_reference, 8-bit, base64).
- frames: per eye and phase, the single camera frame (its JPEG as recorded, base64) that matches the reference worst
  (slip.Reference.measure's peak, the score the detector uses), with that peak.
- meta: the installed model_meta.json's input keys (crop and size), so the pupil and iris finders see the model's input.
- guest_closed: a stand-in for someone else's closed eye: the left camera's closed-eye frames that match the RIGHT eye's
  reference worst (another eye's picture where an eye sits), the three lowest, with that peak.

Read only. Run with the training toolchain's python on the CPU:
  set CUDA_VISIBLE_DEVICES=-1
  %LOCALAPPDATA%\\DreamAirEye\\eye\\toolchain\\venv\\Scripts\\python.exe tests\\AppTests\\fixtures\\make_presence_frames.py
"""
import base64
import csv
import gzip
import json
import os
import sys
from pathlib import Path

import cv2
import numpy as np

HERE = Path(__file__).resolve().parent
sys.dont_write_bytecode = True
sys.path.insert(0, str(HERE.parents[2] / "tools"))
from dae_eye import slip  # noqa: E402

ROOT = Path(os.path.expandvars(r"%LOCALAPPDATA%\DreamAirEye\eye\DreamAir"))
SESSION = "2026-12-14_20-08-43"
PHASES = ("open_relaxed", "closed", "closed_tight", "squint", "wink_left", "wink_right", "blink_natural", "grid_edge")
META_KEYS = ("format", "version", "input_size", "right_eye_mirrored", "resize", "normalise", "input", "crop", "crop_px", "crop_frame")
STRIDE = 2


def main():
    meta = json.loads((ROOT / "model_meta.json").read_text(encoding="utf-8"))
    refs = {e: slip.Reference.from_json(meta["slip_reference"][e]) for e in ("left", "right")}
    rows = {"left": [], "right": []}
    with open(ROOT / "sessions" / SESSION / "labels.csv", newline="") as f:
        for r in csv.DictReader(f):
            if r["phase"] in PHASES:
                rows[r["eye"]].append(r)
    frames = []
    for eye in ("left", "right"):
        ref = refs[eye]
        worst = {}
        with open(ROOT / "sessions" / SESSION / (eye + ".bin"), "rb") as f:
            for r in rows[eye][::STRIDE]:
                f.seek(int(r["byte_offset"]))
                jpeg = f.read(int(r["byte_len"]))
                g = cv2.imdecode(np.frombuffer(jpeg, np.uint8), cv2.IMREAD_GRAYSCALE)
                if g is None or g.shape != ref.shape:
                    continue
                peak = ref.measure(g.astype(np.float32))[2]
                if r["phase"] not in worst or peak < worst[r["phase"]][0]:
                    worst[r["phase"]] = (peak, int(r["frame_id"]), jpeg)
        for ph in PHASES:
            peak, fid, jpeg = worst[ph]
            frames.append({"eye": eye, "phase": ph, "frame_id": fid, "peak": round(float(peak), 4), "jpeg": base64.b64encode(jpeg).decode("ascii")})
            print(eye, ph, fid, round(peak, 3))
    guest = []
    with open(ROOT / "sessions" / SESSION / "left.bin", "rb") as f:
        for r in rows["left"]:
            if r["phase"] not in ("closed", "closed_tight"):
                continue
            f.seek(int(r["byte_offset"]))
            jpeg = f.read(int(r["byte_len"]))
            g = cv2.imdecode(np.frombuffer(jpeg, np.uint8), cv2.IMREAD_GRAYSCALE)
            if g is not None and g.shape == refs["right"].shape:
                guest.append((refs["right"].measure(g.astype(np.float32))[2], int(r["frame_id"]), r["phase"], jpeg))
    guest.sort(key=lambda x: x[0])
    guest_closed = [{"phase": ph, "frame_id": fid, "peak": round(float(p), 4), "jpeg": base64.b64encode(j).decode("ascii")} for p, fid, ph, j in guest[:3]]
    print("guest", [(g["phase"], g["peak"]) for g in guest_closed])
    doc = {"generator": "make_presence_frames.py", "session": SESSION, "width": 200, "height": 200, "guest_closed": guest_closed,
           "reference": {e: base64.b64encode(refs[e].gray.tobytes()).decode("ascii") for e in refs}, "frames": frames,
           "meta": {k: meta[k] for k in META_KEYS if k in meta}}
    with gzip.open(HERE.parents[1] / "private" / "presence_frames.json.gz", "wt", encoding="utf-8") as f:
        json.dump(doc, f)


if __name__ == "__main__":
    main()
