# The app eye tracking: ONNX export, model_meta.json and train_status.json (model format "dae-eye" v3, v3.1 with a pupil head,
# v3.2 with iris and lid heads).
# Based on ideas from Dream Air Eye Tracking by Venti FBT LLC (its ONNX contract), used with the author's permission;
# this is the app's own implementation.
import json
import os
import time
from pathlib import Path

import numpy as np
import torch

from .data import LID_U, crop_px
from .model import GAZE_SCALE_DEG, IRIS_OUTPUT, LID_OUTPUT, PRESENT_OUTPUT, PUPIL_OUTPUT

FORMAT = "dae-eye"
VERSION = 3
VERSION_PRESENT = 3.3   # with a present head (an eye in the picture or not)
VERSION_SHAPES = 3.2    # with an iris or lid head (a v3.1 pupil-only model keeps "version" 3 and "pupil_output": true)
TRAINER = "dae_eye 1"


def write_json(path, obj):
    """Atomic write (tmp file, then replace), so the app never reads half a file."""
    path = Path(path)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(json.dumps(obj, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def write_status(out_dir, **kw):
    try:
        write_json(Path(out_dir) / "train_status.json", {"time": time.time(), **kw})
    except OSError:
        pass


def meta_for(cfg, crop, frame, metrics, info, pupil=False, slip_refs=None, slip_offsets=None, iris=False, lid=False, present=False):
    """model_meta.json v3 (see the contract): the v2 keys plus format, crop and preprocessing; v3.1 adds the pupil output,
    v3.2 the iris and lid outputs ("version" 3.2). slip_refs {eye: slip.Reference} and slip_offsets {session: {eye: (dx,
    dy)}} add "slip_reference" / "slip_offsets"."""
    size = cfg["size"]
    m = {"format": FORMAT, "version": VERSION_PRESENT if present else VERSION_SHAPES if (iris or lid) else VERSION, "trainer": TRAINER,
         "exported": time.strftime("%Y-%m-%d %H:%M:%S"),
         "input_size": size,
         "input": {"name": "input", "shape": ["n", 2, size, size], "dtype": "float32", "channels": ["image", "eye_id"]},
         "right_eye_mirrored": True}
    if crop:
        m["crop"] = {e: [round(float(v), 6) for v in crop[e]] for e in ("left", "right")}
        m["crop_frame"] = [int(frame[1]), int(frame[0])]
        m["crop_px"] = {e: list(crop_px(crop[e], frame[1], frame[0])) for e in ("left", "right")}
    else:
        m["crop"] = {e: [0.0, 0.0, 1.0, 1.0] for e in ("left", "right")}
    outputs = {"gaze": [2], "gaze_logvar": [2], "openness": [1], "squint": [1], "wide": [1], "brow_up": [1], "brow_down": [1]}
    if pupil:
        outputs[PUPIL_OUTPUT] = [3]
    if iris:
        outputs[IRIS_OUTPUT] = [4]
    if lid:
        outputs[LID_OUTPUT] = [10]
        m["lid_u"] = list(LID_U)
    if present:
        outputs[PRESENT_OUTPUT] = [1]
    m.update({"resize": "area", "normalise": "per_image_std4", "gaze_scale_deg": GAZE_SCALE_DEG, "outputs": outputs,
              "pupil_output": bool(pupil), "iris_output": bool(iris), "lid_output": bool(lid), "present_output": bool(present),
              "architecture": {"width": cfg.get("width", 32), "depth": cfg.get("depth", 1)},
              "metrics": metrics})
    if slip_refs:
        m["slip_reference"] = {e: r.to_json() for e, r in slip_refs.items()}
    if slip_offsets is not None:
        m["slip_offsets"] = {s: {e: [int(v[0]), int(v[1])] for e, v in o.items()} for s, o in slip_offsets.items()}
    m.update(info)
    return m


def export(model, out_dir, cfg, crop, frame, metrics, info, slip_refs=None, slip_offsets=None):
    """Writes model.onnx and model_meta.json (each atomically). Returns the meta."""
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    dev = next(model.parameters()).device
    model.eval()
    m = model.to("cpu").float()
    tmp = out_dir / "model.onnx.tmp"
    dummy = torch.zeros(1, 2, cfg["size"], cfg["size"])
    names = list(model.outputs)
    kwargs = dict(input_names=["input"], output_names=names, dynamic_axes={k: {0: "n"} for k in ["input"] + names},
                  opset_version=17)
    try:
        torch.onnx.export(m, dummy, str(tmp), dynamo=False, **kwargs)
    except TypeError:          # torch without the dynamo argument
        torch.onnx.export(m, dummy, str(tmp), **kwargs)
    check_onnx(m, tmp, cfg["size"])
    os.replace(tmp, out_dir / "model.onnx")
    meta = meta_for(cfg, crop, frame, metrics, info, pupil=PUPIL_OUTPUT in names, slip_refs=slip_refs,
                    slip_offsets=slip_offsets, iris=IRIS_OUTPUT in names, lid=LID_OUTPUT in names, present=PRESENT_OUTPUT in names)
    write_json(out_dir / "model_meta.json", meta)
    model.to(dev)
    return meta


def check_onnx(model, path, size):
    """The exported graph must give what PyTorch gives (batch 1 and 2), when onnxruntime is installed."""
    try:
        import onnxruntime as ort
    except ImportError:
        return
    sess = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    for n in (1, 2):
        x = torch.randn(n, 2, size, size)
        with torch.no_grad():
            ref = [t.numpy() for t in model(x)]
        got = sess.run(None, {"input": x.numpy()})
        if [o.name for o in sess.get_outputs()] != list(model.outputs):
            raise RuntimeError("ONNX export check failed: the outputs are not " + ", ".join(model.outputs))
        for a, b, name in zip(ref, got, model.outputs):
            if a.shape != b.shape or not np.allclose(a, b, atol=1e-3, rtol=1e-3):
                raise RuntimeError(f"ONNX export check failed on {name}")
