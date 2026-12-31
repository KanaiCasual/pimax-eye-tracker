"""Makes slip_cases.json.gz for AppTests' EyeSlip group: what the app's reference implementation
(tools/dae_eye/slip.py, data.prep_eye) gives, so the C# port (app/Eye/EyeSlip.cs, EyeInputSpec) can be held to it.

- measures: reference pictures and mean pictures (8-bit, base64), slip.Reference(ref).measure(mean) -> dx, dy, peak. Synthetic
  eye-like pictures whose face moves by a known shift while camera-fixed bright spots stay put, and means built from the
  user's recordings (read only).
- from_mean: a sum of 120 frames (base64 uint16) and the reference picture slip.Reference makes of the sum over 120.
- traces: SlipFollower fed frame by frame (frames rebuilt in C# by the same integer formula: the base picture moved with
  repeated edges, the spots on top, deterministic noise), its offset after every frame.
- prep: data.prep_eye(..., offset) of one picture for in-frame offsets and ones that would reach past the edges (the crop slid
  back inside, data.crop_rect) (sha256 of the 8-bit output).

Run with the training toolchain's python on the CPU:
  set CUDA_VISIBLE_DEVICES=-1
  %LOCALAPPDATA%\\DreamAirEye\\eye\\toolchain\\venv\\Scripts\\python.exe tests\\AppTests\\fixtures\\make_slip_cases.py
"""
import base64
import gzip
import hashlib
import io
import json
import os
import sys
from pathlib import Path

import cv2
import numpy as np

HERE = Path(__file__).resolve().parent
sys.dont_write_bytecode = True
sys.path.insert(0, str(HERE.parents[2] / "tools"))
from dae_eye import data, slip  # noqa: E402

W = H = 200
SESSIONS = Path(os.path.expandvars(r"%LOCALAPPDATA%\DreamAirEye\eye\DreamAir\sessions"))
REAL = ("2026-12-12_11-56-07", "2026-12-13_21-16-41")


PICTURES, _INDEX = [], {}


def pic(a):
    """An 8-bit 200x200 picture's index in the fixture's "pictures" (each stored once, base64)."""
    a = np.ascontiguousarray(a, np.uint8)
    key = a.tobytes()
    if key not in _INDEX:
        _INDEX[key] = len(PICTURES)
        PICTURES.append(base64.b64encode(key).decode("ascii"))
    return _INDEX[key]


def u8(a):
    return np.clip(np.asarray(a, np.float32) + 0.5, 0, 255).astype(np.uint8)


# ------------------------------------------------------------------ synthetic eye-like pictures
def canvas(seed, size=320):
    """A face around one eye, bigger than the camera's view so it can move: skin texture, the eye's outline, sclera,
    iris, pupil, lashes, a brow."""
    rng = np.random.default_rng(seed)
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    c = size / 2
    skin = 95 + 25 * np.sin(xx / 37.0 + seed) * np.cos(yy / 29.0) + cv2.GaussianBlur(rng.normal(0, 18, (size, size)).astype(np.float32), (0, 0), 3)
    img = skin.copy()
    ex, ey = c + rng.uniform(-8, 8), c + rng.uniform(-6, 6)
    a, b = 62 + rng.uniform(-6, 6), 30 + rng.uniform(-4, 4)
    eye = ((xx - ex) / a) ** 2 + ((yy - ey) / b) ** 2 <= 1
    img[eye] = 165 + 10 * np.sin(xx[eye] / 9.0)
    ix, iy = ex + rng.uniform(-15, 15), ey + rng.uniform(-4, 4)
    r = np.hypot(xx - ix, yy - iy)
    iris = eye & (r <= 24)
    img[iris] = 70 + 25 * np.cos(np.arctan2(yy - iy, xx - ix)[iris] * 9) * (r[iris] / 24)
    img[eye & (r <= 9)] = 18
    rim = np.abs(((xx - ex) / a) ** 2 + ((yy - ey) / b) ** 2 - 1) < 0.08
    img[rim] = 40
    for k in range(18):                                  # lashes along the upper lid
        t = -0.9 + 1.8 * k / 17
        x0, y0 = ex + a * t, ey - b * np.sqrt(max(0.0, 1 - t * t))
        cv2.line(img, (int(x0), int(y0)), (int(x0 + 4 * t), int(y0 - 9)), 30, 1)
    brow = (np.abs(yy - (ey - b - 30 + 0.004 * (xx - ex) ** 2)) < 7) & (np.abs(xx - ex) < a + 10)
    img[brow] = 55
    return cv2.GaussianBlur(img, (0, 0), 0.8)


def spots(seed):
    """Camera-fixed bright spots (the LED reflections), 8-bit: 0 or near 255."""
    rng = np.random.default_rng(1000 + seed)
    s = np.zeros((H, W), np.float32)
    for _ in range(6):
        cv2.circle(s, (int(rng.uniform(30, 170)), int(rng.uniform(40, 160))), int(rng.uniform(2, 4)), 255, -1)
    return s


def view(cv, dx, dy):
    """The camera's 200x200 view of the face moved by (dx, dy) (sub-pixel allowed)."""
    size = cv.shape[0]
    m = np.float32([[1, 0, dx - (size - W) / 2], [0, 1, dy - (size - H) / 2]])
    return cv2.warpAffine(cv, m, (W, H), flags=cv2.INTER_LINEAR, borderMode=cv2.BORDER_REFLECT_101)


def picture(cv, sp, dx, dy, noise_seed=None, frames=1):
    """A mean of `frames` noisy views with the spots on top (float32)."""
    rng = np.random.default_rng(noise_seed)
    acc = np.zeros((H, W), np.float32)
    for _ in range(frames):
        f = view(cv, dx, dy) + (rng.normal(0, 4, (H, W)).astype(np.float32) if noise_seed is not None else 0)
        acc += np.maximum(np.clip(f, 0, 255), sp)
    return acc / frames


# ------------------------------------------------------------------ follower frames (rebuilt in C# the same way)
def noise(k):
    i = np.arange(W * H, dtype=np.uint64)
    h = (i * np.uint64(2654435761) + np.uint64(k) * np.uint64(40503) + np.uint64(12345)) & np.uint64(0xFFFFFFFF)
    return ((h >> np.uint64(13)) % np.uint64(7)).astype(np.int32).reshape(H, W) - 3


def trace_frame(base, sp, k, sx, sy):
    f = slip.shift(base, sx, sy).astype(np.int32)
    f = np.maximum(f, sp.astype(np.int32)) + noise(k)
    return np.clip(f, 0, 255).astype(np.uint8)


def run_trace(name, base, sp, steps, trained):
    ref = slip.Reference(np.maximum(base, sp)) if trained else None
    f = slip.SlipFollower(ref)
    if not trained:
        f.capture()
    out = []
    for k, (t, op, sx, sy) in enumerate(steps):
        f.feed(trace_frame(base, sp, k, sx, sy), op, t)
        out.append({"ox": f.offset_x, "oy": f.offset_y, "x": f.offset[0], "y": f.offset[1], "state": f.state,
                    "peak": None if f.peak != f.peak else f.peak})
    return {"name": name, "trained": trained, "base": pic(base), "spots": pic(sp),
            "t": [s[0] for s in steps], "open": [s[1] for s in steps], "sx": [s[2] for s in steps], "sy": [s[3] for s in steps],
            "out": out}


def schedule(fps, jitter, path, seconds, blink_every):
    steps, t, k = [], 0.0, 0
    while t < seconds:
        sx, sy = path(t)
        op = 0.2 if blink_every and (k % blink_every) < 6 else 0.95 - 0.02 * ((k * 7) % 5)
        steps.append((round(t, 6), op, int(sx), int(sy)))
        t += 1.0 / fps + jitter * (((k * 37) % 11) - 5) / 5.0
        k += 1
    return steps


def main():
    out = {"generator": "make_slip_cases.py", "width": W, "height": H, "pictures": PICTURES, "measures": [], "traces": [], "prep": []}
    # synthetic measures: the face moved by a known shift, the spots fixed
    for seed in (1, 2, 3):
        cv, sp = canvas(seed), spots(seed)
        ref = u8(picture(cv, sp, 0, 0, noise_seed=seed, frames=30))
        for dx, dy in ((0, 0), (7, -4), (-12, 9), (5.5, -2.25), (-33, 31)):
            mean = u8(picture(cv, sp, dx, dy, noise_seed=1000 * seed + abs(int(dx * 4)) + 7, frames=30))
            dxm, dym, peak = slip.Reference(ref).measure(mean)
            out["measures"].append({"name": f"synthetic {seed} shift {dx:+g},{dy:+g}", "true": [dx, dy], "ref": pic(ref), "mean": pic(mean),
                                    "dx": dxm, "dy": dym, "peak": peak})
    # the user's recordings: each eye's mean open-eye picture of two recordings against each other, and one moved
    sessions = [data.Session(SESSIONS / n) for n in REAL]
    means = slip.session_means(sessions, n=200, log=lambda s: None)
    a, b = means[REAL[0]], means[REAL[1]]
    for eye in ("left", "right"):
        ref = slip.Reference(a[eye])
        for label, m in ((f"recording B {eye}", u8(b[eye])), (f"recording A {eye} moved +6,-5", slip.shift(ref.gray, 6, -5))):
            dxm, dym, peak = ref.measure(m)
            out["measures"].append({"name": "user " + label, "true": None, "ref": pic(ref.gray), "mean": pic(m), "dx": dxm, "dy": dym, "peak": peak})
    # a live reference from a float mean, as SlipFollower's capture makes it: the sum of 120 frames over 120 (float32)
    total = np.round(a["left"] * slip.CAPTURE_FRAMES).astype(np.uint16)
    fm = total.astype(np.float32) / slip.CAPTURE_FRAMES
    out["from_mean"] = {"sum_u16": base64.b64encode(total.tobytes()).decode("ascii"), "frames": slip.CAPTURE_FRAMES,
                        "gray_sha256": hashlib.sha256(slip.Reference(fm).gray.tobytes()).hexdigest()}
    # follower traces
    cv, sp = canvas(4), spots(4).astype(np.uint8)
    base = u8(view(cv, 0, 0))

    def ramp(t):
        if t < 2.2:
            return 0, 0
        if t < 3.2:
            return 10 * (t - 2.2), -6 * (t - 2.2)
        if t < 6.5:
            return 10, -6
        return -15, 8

    out["traces"].append(run_trace("live reference, slip, blinks, a jump", base, sp, schedule(60, 0.002, ramp, 9.5, 47), False))
    out["traces"].append(run_trace("trained reference, already slipped", base, sp,
                                   schedule(90, 0.0, lambda t: (-22, 12) if t < 4 else (-5, 3), 7.0, 0), True))
    # prep_eye with an offset: the crop as the v3 meta's (data.DEFAULT_CROP), in-frame and slid back from past the edges
    pic_ = u8(b["left"])
    out["prep_picture"] = pic(pic_)
    for eye in ("left", "right"):
        for off in ((0, 0), (5, -3), (-12, 7), (0, -1), (40, 30), (-30, -20), (70, -80), (-150, 10)):
            px = data.prep_eye(pic_, eye, 112, data.DEFAULT_CROP[eye], True, off)
            out["prep"].append({"eye": eye, "offset": list(off), "sha256": hashlib.sha256(px.tobytes()).hexdigest()})
    raw = json.dumps(out, separators=(",", ":")).encode("utf-8")
    buf = io.BytesIO()
    with gzip.GzipFile(fileobj=buf, mode="wb", mtime=0) as g:
        g.write(raw)
    (HERE.parents[1] / "private" / "slip_cases.json.gz").write_bytes(buf.getvalue())
    print(f"{len(out['measures'])} measures, {len(out['traces'])} traces, {len(out['prep'])} prep cases, {len(buf.getvalue()) // 1024} KB")
    for m in out["measures"]:
        print(f"  {m['name']}: {m['dx']:+.2f}, {m['dy']:+.2f} (match {m['peak']:.3f})")
    for tr in out["traces"]:
        print(f"  {tr['name']}: last offset {tr['out'][-1]['x']}, {tr['out'][-1]['y']} ({tr['out'][-1]['state']})")


if __name__ == "__main__":
    main()
