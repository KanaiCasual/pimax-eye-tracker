# Golden vectors for the app's eye-tracking post-processing (app/Eye: EyeCalibration, EyePost, EyeFilters,
# EyeOutputs), made by the original Python code it is ported from: Dream Air Eye Tracking
# (eyetrack/live.py, eyetrack/autocal.py, eyetrack/osc.py), Copyright (C) 2026 Venti FBT LLC, used with the
# author's permission. See ATTRIBUTION.txt.
#
# Run with the original's venv (it has onnxruntime, opencv and numpy):
#   <DreamAirEyeTracking>\build-tools\venv\Scripts\python.exe tests\eye-golden\make_golden.py [--src <DreamAirEyeTracking>]
# Writes tests\private\golden.json (never committed: it holds a real person's gaze).
import argparse
import json
import math
import random
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
P_KEYS = ("yaw", "pitch", "logvar", "open", "squint", "wide", "brow_up", "brow_down")
OUT_KEYS = ("left_yaw", "left_pitch", "right_yaw", "right_pitch", "vergence", "conf_l", "conf_r", "open_l", "open_r",
            "squint_l", "squint_r", "wide_l", "wide_r", "brow_up_l", "brow_up_r", "brow_down_l", "brow_down_r")


def r6(x):
    return round(x, 6)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", required=True, help="a copy of Dream Air Eye Tracking")
    ap.add_argument("--session", default="2026-12-11_23-22-45")
    ap.add_argument("--out", default=str(HERE.parent / "private" / "golden.json"))
    a = ap.parse_args()
    src = Path(a.src)
    sys.path.insert(0, str(src))
    import numpy as np
    from eyetrack.config import DEFAULTS
    from eyetrack.live import Calibration, PostProcessor, Predictor, to_etvr, OneEuro, LidFilter
    from eyetrack.autocal import AutoLids
    from eyetrack.mjpeg import decode_gray
    from eyetrack import osc

    lc0 = dict(DEFAULTS["live"])
    models = src / "App" / "models"
    calib_path = models / "calibration.json"
    calib_json = json.loads(calib_path.read_text(encoding="utf-8"))
    pred = Predictor(models, log=lambda *_: None)
    assert pred.ready, "no model"

    sess = src / "App" / "data" / "sessions" / a.session
    rows = [l.rstrip("\n").split(",") for l in open(sess / "labels.csv", encoding="utf-8")]
    head, rows = rows[0], rows[1:]
    col = {n: i for i, n in enumerate(head)}
    bins = {e: open(sess / f"{e}.bin", "rb").read() for e in ("left", "right")}

    def jpeg(r):
        off, n = int(r[col["byte_offset"]]), int(r[col["byte_len"]])
        return bins[r[col["eye"]]][off:off + n]

    # Compact layout (the C# test reads it by position): a prediction is [yaw, pitch, logvar, open, squint, wide,
    # brow_up, brow_down] or null for an absent eye; an output is OUT_KEYS in order; a frame is
    # [t, raw_left, raw_right, cal_left, cal_right, out] (raw null for synthetic frames).
    def pvec(v):
        return None if v is None else [float(v[k]) for k in P_KEYS]

    def ovec(out):
        return [float(out[k]) for k in OUT_KEYS]

    def run_segment(name, first_row, pairs, lc, etvr_frames=0):
        calib = Calibration(calib_path)
        post = PostProcessor(lc)
        frames, etvr = [], []
        i = first_row
        while len(frames) < pairs:
            rl, rr = rows[i], rows[i + 1]
            i += 2
            if rl[col["eye"]] != "left" or rr[col["eye"]] != "right":
                i -= 1
                continue
            grays = {"left": decode_gray(jpeg(rl)), "right": decode_gray(jpeg(rr))}
            raw = pred.predict(grays)
            t = float(rr[col["t_session"]])
            cal = {}
            for e, v in raw.items():
                y, p = calib.gaze(e, v["yaw"], v["pitch"])
                cal[e] = dict(v, yaw=y, pitch=p, open=calib.openness(e, v["open"]))
            out = post(cal, t)
            keep_raw = len(frames) < 30  # the raw model outputs of the first frames only (calibration check), to keep the file small
            frames.append([t, pvec(raw.get("left")) if keep_raw else None, pvec(raw.get("right")) if keep_raw else None,
                           pvec(cal.get("left")), pvec(cal.get("right")), ovec(out)])
            if len(etvr) < etvr_frames:
                vals = to_etvr(out, lc)
                etvr.append("".join(osc.message(f"/avatar/parameters/v2/{k}", v).hex() for k, v in vals.items()))
        return {"name": name, "live": lc, "frames": frames, "etvr": etvr}

    def first(phase, after_s):
        for i, r in enumerate(rows):
            if r[col["phase"]] == phase and float(r[col["t_session"]]) >= after_s and r[col["eye"]] == "left":
                return i
        raise SystemExit("no " + phase)

    segments = [
        run_segment("blink_natural", first("blink_natural", 230.6), 160, lc0, etvr_frames=12),
        run_segment("wink_left", first("wink_left", 164.0), 80, lc0),
        run_segment("grid", first("grid", 20.0), 80, dict(lc0, yaw_offset_deg=1.5, pitch_offset_deg=-2.0)),
    ]

    # Synthetic stream: absent eyes, winks, both eyes closed (held gaze), brows on, not fused, gains.
    rnd = random.Random(7)

    def synth(n, lc, seed):
        rnd.seed(seed)
        post = PostProcessor(lc)
        frames = []
        t = 10.0
        yaw, pitch = 0.0, 0.0
        for k in range(n):
            t = r6(t + 1 / 60 + rnd.uniform(-0.002, 0.002))
            if k % 37 == 0:
                yaw, pitch = rnd.uniform(-25, 25), rnd.uniform(-18, 18)
            base_open = 1.0
            ph = k % 90
            if 20 <= ph < 26:
                base_open = 0.05          # blink
            p = {}
            for e in ("left", "right"):
                if (e == "left" and 50 <= ph < 54) or (e == "right" and 60 <= ph < 63):
                    continue              # eye missing
                o = base_open
                if e == "left" and 70 <= ph < 82:
                    o = 0.02              # wink
                v = {"yaw": yaw + rnd.gauss(0, 1.5) + (2.0 if e == "left" else -2.0), "pitch": pitch + rnd.gauss(0, 1.0),
                     "logvar": rnd.uniform(-5.5, -1.0), "open": o + rnd.uniform(-0.08, 0.15),
                     "squint": rnd.uniform(0, 0.6), "wide": rnd.uniform(0, 0.6),
                     "brow_up": rnd.uniform(0, 0.5), "brow_down": rnd.uniform(0, 0.5)}
                p[e] = {k_: r6(x) for k_, x in v.items()}
            out = post(p, t)
            frames.append([t, None, None, pvec(p.get("left")), pvec(p.get("right")), ovec(out)])
        return frames

    lc_syn = dict(lc0, brow_gain=1.3, squint_gain=1.2, wide_gain=0.9)
    segments.append({"name": "synthetic", "live": lc_syn, "frames": synth(180, lc_syn, 11)})
    lc_nf = dict(lc0, fuse_eyes=False, wink_enabled=False, side_link_boost=0.0)
    segments.append({"name": "synthetic_unfused", "live": lc_nf, "frames": synth(90, lc_nf, 12)})

    # Filters alone.
    def filt_seq(n, seed):
        r = random.Random(seed)
        t, xs = 0.0, []
        for k in range(n):
            t = r6(t + r.choice([1 / 60, 1 / 30, 0.0, 1e-5, 0.004]))
            x = 1.0 if (k // 15) % 3 else 0.1
            xs.append((t, r6(x + r.uniform(-0.1, 0.1))))
        return xs
    seq = filt_seq(200, 3)
    oe = OneEuro(1.2, 0.04)
    lf = LidFilter(6.0, 1.0, close_below=0.35)
    filters = {"input": [[t, x] for t, x in seq], "one_euro": [oe(x, t) for t, x in seq], "lid": [lf(x, t) for t, x in seq]}

    # AutoLids: 130 s at 10 Hz (inputs, null = eye absent); open_ref after each feed where it changed.
    class C:
        data = {"left": {"A": [[1, 0, 0], [0, 1, 0]], "open_ref": 1.0, "closed_ref": 0.0},
                "right": {"A": [[1, 0, 0], [0, 1, 0]], "open_ref": 0.95, "closed_ref": 0.0}}
    al = AutoLids(C)
    r = random.Random(5)
    al_in, al_refs = [], []
    t, last = 100.0, None
    for k in range(1300):
        t = r6(t + 0.1)
        raw = {}
        if k % 50 != 0:
            raw["left"] = {"open": r6(r.uniform(0.6, 1.3) if k % 7 else r.uniform(0.0, 0.4))}
        if k > 150:
            raw["right"] = {"open": r6(r.uniform(0.75, 0.95))}
        al.feed(raw, t)
        al_in.append([t, raw.get("left", {}).get("open"), raw.get("right", {}).get("open")])
        refs = (C.data["left"]["open_ref"], C.data["right"]["open_ref"])
        if refs != last:
            al_refs.append([k, refs[0], refs[1]])
            last = refs
    autolids = {"input": al_in, "refs": al_refs}

    # Calibration fit.
    fits = []
    for n in (0, 1, 2, 3, 5, 7):
        r = random.Random(n)
        P = [(r.uniform(-20, 20), r.uniform(-15, 15)) for _ in range(n)]
        T = [(1.1 * y + 0.05 * p + 1.0 + r.gauss(0, 0.5), -0.1 * y + 0.9 * p - 2 + r.gauss(0, 0.5)) for y, p in P]
        fits.append({"pred": P, "true": T, "A": Calibration.fit(P, T)})
    P = [(0, 0), (-17.5, 0), (17.5, 0), (0, 14), (0, -14)]
    T = [(3 * y + 4, -2 * p) for y, p in P]  # far out of range: clamps
    fits.append({"pred": P, "true": T, "A": Calibration.fit(P, T)})

    golden = {"source": "Dream Air Eye Tracking eyetrack/live.py + autocal.py + osc.py", "session": a.session,
              "calibration": calib_json, "model_gaze_err_deg": (pred.meta.get("metrics") or {}).get("gaze_err_deg"),
              "segments": segments, "filters": filters, "autolids": autolids, "fits": fits}
    Path(a.out).write_text(json.dumps(golden, separators=(",", ":"), allow_nan=False), encoding="utf-8")
    print(a.out, Path(a.out).stat().st_size, "bytes")


if __name__ == "__main__":
    main()
