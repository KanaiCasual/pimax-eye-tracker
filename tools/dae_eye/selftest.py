# The app eye tracking: toolchain self-test for the app's eye trainer.
# Based on ideas from Dream Air Eye Tracking by Venti FBT LLC (eyetrack/selftest_train.py), used with the author's
# permission; this is the app's own implementation.
"""Checks the training tools end to end without a headset: writes two small synthetic recordings (with pupil marks, iris
and eye-outline shapes, finder labels in labels_auto.json and the slip_push and tilted-wink prompts), checks the labels,
trains 2 rounds, exports (v3.2: pupil, iris and lid outputs), loads the model in onnxruntime, checks it against PyTorch
and times it; then checks that the same recordings without the finder labels give a v3.1 model, and no marks a v3.0 one.

    python -u -m dae_eye.selftest
Prints PASS or FAIL: <why> as its last line (EyeToolchain reads it); exit code 0 or 1.
"""
import csv
import json
import math
import shutil
import sys
import tempfile
import time
from pathlib import Path

import numpy as np

COLUMNS = ["frame_id", "eye", "byte_offset", "byte_len", "stream_seq", "t_session", "step_index", "kind", "phase", "settle",
           "target_yaw_deg", "target_pitch_deg", "openness_l", "openness_r", "squint", "wide", "brow_up", "brow_down",
           "gaze_valid_l", "gaze_valid_r", "target_dist_m"]


def fake_eye(cv2, rng, yaw, pitch, openness, right, pupil=7):
    """A 200x200 grey 'eye': skin, an almond opening as high as the lid is open, an iris and pupil where it looks."""
    img = np.full((200, 200), 150, np.uint8)
    img = cv2.add(img, (rng.random((200, 200)) * 20).astype(np.uint8))
    cx, cy = 70 + yaw * 1.6, 60 - pitch * 1.6
    if openness > 0.05:
        mask = np.zeros_like(img)
        cv2.ellipse(mask, (70, 60), (45, max(2, int(28 * openness))), 0, 0, 360, 255, -1)
        eye = np.full_like(img, 210)
        cv2.circle(eye, (int(cx), int(cy)), 16, 90, -1)
        cv2.circle(eye, (int(cx), int(cy)), pupil, 20, -1)
        img = np.where(mask > 0, eye, img)
    cv2.line(img, (25, 60 - int(28 * openness)), (115, 60 - int(28 * openness)), 60, 2)
    return img[:, ::-1].copy() if right else img


def fake_gasket(cv2, rng):
    """A 200x200 picture with no eye in it: the headset's soft gasket (dark, a seam and a fold, fabric noise)."""
    img = np.full((200, 200), 70, np.uint8)
    img = cv2.add(img, (rng.random((200, 200)) * 40).astype(np.uint8))
    cv2.line(img, (0, 40 + int(rng.integers(0, 120))), (199, 90 + int(rng.integers(0, 80))), 130, 6)
    cv2.line(img, (20 + int(rng.integers(0, 150)), 0), (60 + int(rng.integers(0, 130)), 199), 30, 9)
    return img


def pupil_at(yaw, pitch, right):
    """Where fake_eye draws the pupil (the eye's own yaw), in camera pixels (a pixel's centre at +0.5), unmirrored frame."""
    x, y = int(70 + yaw * 1.6) + 0.5, int(60 - pitch * 1.6) + 0.5
    return (200.0 - x if right else x), y


def ellipse_lids(openness, right, shift=(0, 0), n=37):
    """Where fake_eye's eye opening is: its upper and lower edge as polylines (camera px, a pixel's centre at +0.5,
    unmirrored frame), moved by a slip shift."""
    b = max(2, int(28 * openness))
    t = np.linspace(np.pi, 0, n)
    xs = 70.5 + 45 * np.cos(t)
    xs = 200.0 - xs if right else xs
    xs = xs + shift[0]
    yc = 60.5 + shift[1]
    return [[float(x), float(yc - b * np.sin(a))] for x, a in zip(xs, t)], \
           [[float(x), float(yc + b * np.sin(a))] for x, a in zip(xs, t)]


def lid_at(x, openness, right, shift=(0, 0)):
    """fake_eye's upper and lower lid at camera x (None outside the opening) and how far x is from the opening's centre."""
    b = max(2, int(28 * openness))
    xc = (200.0 - 70.5 if right else 70.5) + shift[0]
    q = (x - xc) / 45.0
    if abs(q) > 1:
        return None, abs(x - xc)
    h = b * np.sqrt(1 - q * q)
    return (60.5 + shift[1] - h, 60.5 + shift[1] + h), abs(x - xc)


BLINK_CENTRES = (30, 65, 100)   # the synthetic blinking prompt's blinks (frame of the prompt, fully shut there)
SLIP_PUSH = ((14, 0), (-12, 6), (0, -10))   # the synthetic slip_push prompts' face shifts (camera px)
NEAR_M = 0.5                                # the synthetic near grid's dot distance
SACCADE_JUMP = (42, 10, 5)                  # the synthetic saccade prompt's dot jumps at its frame 42 to (10°, 5°)
AUTO_PHASES = ("grid", "grid_check", "open_relaxed", "half_closed", "wink_left", "wink_right", "slip_push",
               "wink_left_tilt", "wink_right_tilt")   # the synthetic finders label the open eyes of these


def blink_open(k):
    """The synthetic blinking prompt's openness at its frame k: shut at each BLINK_CENTRES, open 4 frames either side."""
    return min(min(abs(k - c) / 4.0, 1.0) for c in BLINK_CENTRES)


def write_session(cv2, folder, seed, off_dot=False, auto=True, no_eye=True):
    """A synthetic recording, with labels_manual.json: one visible pupil mark per grid prompt and eye (the first grid
    prompt's also with the iris ellipse and the eye outline), a closed mark per closed prompt, and a normal-blinking prompt
    (no openness labels) with three blinks; three slip_push prompts whose face is moved by SLIP_PUSH, and the two tilted
    winks. off_dot adds a grid prompt whose eye looks 20° right while its label says 20° left (the eye wasn't on the dot).
    auto writes labels_auto.json: the drawn pupil, iris and lids of every open eye of AUTO_PHASES, plus one frame of finds
    under the confidence threshold (wrong on purpose). Returns the true pupil per (frame_id, eye) for the open grid frames,
    the true openness per (frame_id, eye) of the blinking prompt, the off-dot prompt's step index (None without one) and
    {"slips": {step index: shift}, "low_conf": (frame_id, eye)}."""
    from .slip import shift as move
    rng = np.random.default_rng(seed)
    folder.mkdir(parents=True)
    nan = float("nan")
    steps = [("grid", y, p, 1.0, 1.0, 0.0) for y in (-20, -10, 0, 10, 20) for p in (-15, 0, 15)]
    steps += [("wink_left", 0, 0, 0.0, 1.0, 0.0), ("wink_right", 0, 0, 1.0, 0.0, 0.0), ("closed", 0, 0, 0.0, 0.0, 0.0),
              ("half_closed", 0, 0, 0.5, 0.5, 0.0), ("squint", 0, 0, nan, nan, 1.0),
              ("open_relaxed", 0, 0, 1.0, 1.0, 0.0)] * 2
    steps += [("grid_check", y, p, 1.0, 1.0, 0.0) for y in (-15, 0, 15) for p in (-10, 10)]
    steps += [("blink_natural", 0, 0, nan, nan, 0.0)]
    slips = {}
    for (dx, dy), (y, p) in zip(SLIP_PUSH, ((0, 0), (10, 0), (0, 10))):
        steps += [("slip_push", y, p, 1.0, 1.0, 0.0)]
        slips[len(steps)] = (dx, dy)          # step indices 35-37: one of them (37) in the held-out prompts
    steps += [("wink_left_tilt", 0, 0, 0.0, 1.0, 0.0), ("wink_right_tilt", 0, 0, 1.0, 0.0, 0.0)]
    # this round's prompts (steps 40-49; 42 and 47, the near and bright grids, are held-out prompts)
    extra = {}
    for phase, yaw, pitch, ol, orr, sq, ex in (
            ("smile", 0, 0, 1.0, 1.0, 0.5, {"draw_open": 0.8}), ("laugh", 0, 0, 0.8, 0.8, 0.8, {"draw_open": 0.7}),
            ("grid_near", 0, 0, 1.0, 1.0, 0.0, {"dist": NEAR_M}),
            ("smile_wink_left", 0, 0, 0.0, 1.0, 0.5, {}), ("smile_wink_right", 0, 0, 1.0, 0.0, 0.5, {}),
            ("grid_bright", 10, 0, 1.0, 1.0, 0.0, {"pupil": 4}),
            ("saccade", -10, 0, 1.0, 1.0, 0.0, {"jump": SACCADE_JUMP, "frames": 84}),
            ("grid_bright", 0, 0, 1.0, 1.0, 0.0, {"pupil": 4}),
            ("brow_up", 0, 0, 1.0, 1.0, 0.0, {"brow_up": 1.0}), ("brow_down", 0, 0, 1.0, 1.0, 0.0, {"brow_down": 1.0})):
        steps += [(phase, yaw, pitch, ol, orr, sq)]
        extra[len(steps)] = ex
    for _ in range(3 if no_eye else 0):     # the headset off: nothing but the gasket in the picture
        steps += [("no_eye", 0, 0, nan, nan, 0.0)]
        extra[len(steps)] = {"gasket": True}
    if off_dot:
        steps += [("grid", -20, 0, 1.0, 1.0, 0.0, 20)]
    from . import data as fd
    bins = {e: open(folder / f"{e}.bin", "wb") for e in ("left", "right")}
    rows, fid, t, marks, truth, blinks, finds = [], 0, 0.0, [], {}, {}, []
    try:
        for si, (phase, yaw0, pitch0, ol, orr, sq, *drawn) in enumerate(steps, start=1):
            sh = slips.get(si, (0, 0))
            ex = extra.get(si, {})
            for k in range(ex.get("frames", 120 if phase == "blink_natural" else 40)):
                settle = "1" if k < 8 else "0"
                yaw, pitch = (ex["jump"][1], ex["jump"][2]) if "jump" in ex and k >= ex["jump"][0] else (yaw0, pitch0)
                looks = drawn[0] if drawn else yaw
                for eye in ("left", "right"):
                    o = orr if eye == "right" else ol
                    shown = blink_open(k) if phase == "blink_natural" else 0.55 if np.isnan(o) else o
                    if phase == "blink_natural" and settle == "0":
                        blinks[(fid, eye)] = shown
                    eye_yaw, eye_pitch = looks if eye == "left" else -looks, pitch
                    if "dist" in ex:                  # each eye turns to the near dot (vergence)
                        ey, eye_pitch = fd.eye_direction(yaw, pitch, eye, 0.064, ex["dist"])
                        eye_yaw = ey if eye == "left" else -ey
                    img = fake_gasket(cv2, rng) if ex.get("gasket") else fake_eye(cv2, rng, eye_yaw, eye_pitch, ex.get("draw_open", shown), eye == "right",
                                                                                    ex.get("pupil", 7))
                    jpg = cv2.imencode(".jpg", move(img, *sh))[1].tobytes()
                    if auto and settle == "0" and phase in AUTO_PHASES and shown >= 0.5 and not drawn:
                        px, py = pupil_at(eye_yaw, pitch, eye == "right")
                        up, lo = ellipse_lids(shown, eye == "right", sh)
                        finds.append({"frame_id": fid, "eye": eye, "pupil": [px + sh[0], py + sh[1]], "pupil_conf": 0.9,
                                      "iris": [px + sh[0], py + sh[1], 16.0], "iris_conf": 0.8,
                                      "lid_upper": up, "lid_lower": lo, "lid_conf": 0.7})
                    f = bins[eye]
                    rows.append({"frame_id": fid, "eye": eye, "byte_offset": f.tell(), "byte_len": len(jpg), "stream_seq": fid // 2,
                                 "t_session": f"{t:.4f}", "step_index": si, "kind": "fixation", "phase": phase, "settle": settle,
                                 "target_yaw_deg": yaw, "target_pitch_deg": pitch,
                                 "openness_l": "" if np.isnan(ol) else ol, "openness_r": "" if np.isnan(orr) else orr,
                                 "squint": sq, "wide": 0.0, "brow_up": ex.get("brow_up", 0.0),
                                 "brow_down": ex.get("brow_down", 0.0),
                                 "gaze_valid_l": 1.0 if (np.isnan(ol) or ol >= 0.6) else 0.0,
                                 "gaze_valid_r": 1.0 if (np.isnan(orr) or orr >= 0.6) else 0.0,
                                 # recordings since the near grid state each row's dot distance; the second session
                                 # leaves it out but for the near grid (older sessions: the geometry's 2 m)
                                 "target_dist_m": ex.get("dist", "" if seed else 2.0)})
                    f.write(jpg)
                    if phase in ("grid", "grid_check") and not drawn:
                        truth[(fid, eye)] = pupil_at(yaw if eye == "left" else -yaw, pitch, eye == "right")
                    if k == 20 and phase in ("grid", "grid_check", "closed") and not drawn:
                        visible = phase != "closed"
                        marks.append({"frame_id": fid, "eye": eye, "step_index": si,
                                      "state": "visible" if visible else "closed",
                                      "pupil": list(truth[(fid, eye)]) if visible else None, "iris_r": 16.0 if visible else None,
                                      "lid_top": None, "lid_bottom": None, "by": "user", "time": "2026-01-01T00:00:00Z"})
                        if si == 1:           # the shapes, as the app's marking tool writes them
                            up, lo = ellipse_lids(shown, eye == "right")
                            cx, cy = truth[(fid, eye)]
                            marks[-1].update({"iris": {"cx": cx, "cy": cy, "rx": 16.5, "ry": 15.5, "angle_deg": 10.0},
                                              "iris_points": [[cx + 16, cy], [cx, cy - 16], [cx - 16, cy]],
                                              "eye_outline": up + lo[-2:0:-1]})
                    fid += 1
                t += 1 / 60
    finally:
        for f in bins.values():
            f.close()
    low = (finds[0]["frame_id"], finds[0]["eye"]) if finds else None
    if low:                                   # a frame where no finder was sure: nothing of it may be used
        finds[0] = {"frame_id": low[0], "eye": low[1], "pupil": [5.0, 5.0], "pupil_conf": 0.3, "iris": [5.0, 5.0, 3.0],
                    "iris_conf": 0.2, "lid_upper": [[0.0, 0.0], [199.0, 0.0]], "lid_lower": None, "lid_conf": 0.1}
    if auto:
        (folder / "labels_auto.json").write_text(json.dumps({"version": 2, "source": "selftest", "frame": [200, 200],
                                                             "frames": finds}), encoding="utf-8")
    with open(folder / "labels.csv", "w", encoding="utf-8", newline="") as f:
        w = csv.DictWriter(f, fieldnames=COLUMNS)
        w.writeheader()
        w.writerows(rows)
    (folder / "meta.json").write_text(json.dumps({"ended": "now", "aborted": False, "topup": False, "ipd_mm": 64,
                                                  "geometry": {"distance_m": 2.0, "head_locked": True},
                                                  "config": {"recorded_by": "DreamAirEye"}}), encoding="utf-8")
    (folder / "labels_manual.json").write_text(json.dumps({"version": 1, "frames": marks}), encoding="utf-8")
    return truth, blinks, (len(steps) if off_dot else None), {"slips": slips, "low_conf": low}


def check_blinks(data, folder, truth):
    """Natural blinks are found in the images: each shut frame labelled at most 0.15, the open frames away from the blinks
    labelled open, nothing open labelled under 0.9. Returns why not, or None."""
    tg = data.Session(folder).blink_targets(data.DEFAULT_CROP)
    if len(tg) < 0.6 * len(truth):
        return f"only {len(tg)} of {len(truth)} blinking frames got an openness label"
    for k, shown in truth.items():
        v = tg.get(k)
        if shown == 0.0 and (v is None or v > 0.15):
            return f"a shut frame of a blink was labelled {v}"
        if v is not None and shown == 1.0 and v < 0.9:
            return f"an open frame was labelled {v:.2f}"
    return None


def check_marks(data, folder, truth):
    """The marks are read and spread over their prompts at the drawn pupil (within 1 px), and the labels land on the
    pupil in the network input (crop, resize, mirror; within 1.5 px). Returns why not, or None."""
    s = data.Session(folder)
    targets = s.pupil_targets()
    seen = {k: v for k, v in targets.items() if v[2] > 0.5}
    marked = sum(1 for m in s.marks.values() if m["state"] == "visible")
    if not marked or len(seen) < 0.8 * marked * 32:
        return f"{marked} pupil marks labelled only {len(seen)} frames"
    if len(targets) - len(seen) != len(s.marks) - marked:
        return "closed marks were not read"
    err = max(np.hypot(v[0] - truth[k][0], v[1] - truth[k][1]) for k, v in seen.items())
    if err > 1.0:
        return f"a spread pupil mark is {err:.1f} px off"
    X, Y, _ = s.load(112, data.DEFAULT_CROP)
    pick = np.nonzero((Y[:, data.PUP_VIS] > 0.5) & ~np.isnan(Y[:, data.PUP_X]))[0]
    ys, xs = np.mgrid[0:112, 0:112] + 0.5
    checked = 0
    for i in pick[::7]:
        dark = X[i] < 50
        if dark.sum() < 0.8 * np.pi * (7 * 112 / 136) ** 2:
            continue                      # the lid covers part of the pupil: its dark part isn't centred on it
        c = np.array([xs[dark].mean(), ys[dark].mean()])
        if np.hypot(*(c - Y[i, data.PUP_X:data.PUP_Y + 1] * 112)) > 1.5:
            return f"a pupil label is off the pupil in the network input ({c} vs {Y[i, data.PUP_X:data.PUP_Y + 1] * 112})"
        checked += 1
    if checked < 20:
        return f"only {checked} pupil labels could be checked in the network input"
    return None


def check_shapes(data, folder, info):
    """The iris and lid labels (labels_auto.json and the marked shapes) land where the drawn eye is in the network input:
    the iris centre on the pupil (concentric) within 1.5 px and its radius within 0.3 px, for both eyes and the slip_push
    prompts' moved faces; the lids at the five u's of the output on the drawn opening within 0.006 of the input (the
    right eye's u mirrored, so its curve reads from the other side of the camera picture), the upper above the lower,
    NaN where the opening doesn't reach; a hand mark counts 1, a finder AUTO_W; the unsure finds are not used."""
    s = data.Session(folder)
    if info["low_conf"] in s.auto:
        return "labels_auto.json: finds under the confidence threshold were used"
    if not s.shapes or not any(v["iris"] and v["upper"] and v["lower"] for v in s.shapes.values()):
        return "labels_manual.json: the iris ellipse and eye outline were not read"
    X, Y, G = s.load(112, data.DEFAULT_CROP)
    ys, xs = np.mgrid[0:112, 0:112] + 0.5
    iris = np.nonzero((Y[:, data.IRIS_VIS] > 0.5) & ~np.isnan(Y[:, data.IRIS_X]))[0]
    if len(iris) < 500:
        return f"only {len(iris)} frames got an iris label"
    marked = iris[Y[iris, data.IRIS_W] == 1.0]
    if len(marked) != 2 or not np.allclose(Y[iris[Y[iris, data.IRIS_W] != 1.0], data.IRIS_W], data.AUTO_W):
        return f"iris label weights: {len(marked)} marked frames (2 expected), the finders' not all {data.AUTO_W}"
    if not (Y[:, data.IRIS_VIS] == 0).any():
        return "the shut prompts give no 'iris not visible' labels"
    checked, eyes, slipped = 0, set(), 0
    for i in list(iris[::9]) + list(marked):
        dark = X[i] < 50
        if dark.sum() < 0.8 * np.pi * (7 * 112 / 136) ** 2:
            continue
        c = np.array([xs[dark].mean(), ys[dark].mean()])
        lab = Y[i, data.IRIS_X:data.IRIS_Y + 1] * 112
        if np.hypot(*(c - lab)) > 1.5:
            return f"an iris label is off the iris in the network input ({c} vs {lab}, eye {int(Y[i, data.EYE])})"
        if abs(Y[i, data.IRIS_R] * 112 - 16 * 112 / 136) > 0.3:
            return f"an iris radius label is {Y[i, data.IRIS_R] * 112:.2f} px, the drawn iris {16 * 112 / 136:.2f} px"
        checked += 1
        eyes.add(int(Y[i, data.EYE]))
        slipped += int(G[i]) in info["slips"]
    if checked < 40 or eyes != {0, 1} or not slipped:
        return f"only {checked} iris labels could be checked in the network input (eyes {eyes}, {slipped} pushed)"
    lid = np.nonzero(np.isfinite(Y[:, data.LID_UP:data.LID_SHUT]).any(1))[0]
    if len(lid) < 500 or (Y[lid, data.LID_W] == 1.0).sum() != 2:
        return f"{len(lid)} frames got a lid label, {(Y[lid, data.LID_W] == 1.0).sum()} of them from the marked outline (2 expected)"
    checked, gaps, eyes = 0, 0, set()
    for i in lid[::5]:
        right, o, sh = Y[i, data.EYE] > 0.5, float(Y[i, data.OPEN]), info["slips"].get(int(G[i]), (0, 0))
        x0, y0, w, h = data.crop_px(data.DEFAULT_CROP["right" if right else "left"], 200, 200)
        for k, u in zip(data.LID_AT, data.LID_U):
            x = x0 + (1 - u if right else u) * w
            want, off = lid_at(x, o, right, sh)
            up, lo = Y[i, data.LID_UP + k], Y[i, data.LID_LO + k]
            if want is None or off > 44.5:
                if off > 45.5 and (np.isfinite(up) or np.isfinite(lo)):
                    return f"a lid label at u {u} where the eye opening doesn't reach ({up}, {lo})"
                gaps += off > 45.5
                continue
            if not (abs(up - (want[0] - y0) / h) < 0.006 and abs(lo - (want[1] - y0) / h) < 0.006 and up < lo):
                return (f"a lid label at u {u} ({'right' if right else 'left'} eye) is {up:.3f}, {lo:.3f}; the drawn lids "
                        f"are at {(want[0] - y0) / h:.3f}, {(want[1] - y0) / h:.3f}")
            checked += 1
            eyes.add(bool(right))
    if checked < 200 or len(eyes) != 2 or not gaps:
        return f"only {checked} lid labels could be checked ({gaps} beyond the opening)"
    return None


def check_slip_push_left_out(data, slip, folder, info):
    """slip_push frames train gaze but stay out of the slip alignment's open-eye pool and the natural-blink labels."""
    s = data.Session(folder)
    labels = [s.label(r, {}) for r in s.rows]
    pushed = [r for r, y in zip(s.rows, labels) if r.get("phase") == "slip_push" and y is not None and y[data.GAZE_OK] > 0.5]
    if not pushed or {int(r["step_index"]) for r in pushed} != set(info["slips"]):
        return "the slip_push prompts got no gaze labels"
    for eye in data.EYES:
        rows = slip.open_rows(s, eye, labels, 10 ** 6)
        if not rows or any(r.get("phase") == "slip_push" for r in rows):
            return "slip_push frames are in the slip alignment's open-eye pool"
    keys = {(int(r["frame_id"]), r["eye"]) for r in pushed}
    if keys & set(s.blink_targets(data.DEFAULT_CROP)):
        return "slip_push frames got natural-blink labels"
    return None


def check_new_labels(data, folders):
    """This round's prompts are labelled as the protocol says: the near grid's gaze from each row's target_dist_m (each eye
    turned in by the vergence; a row without it at the session's distance), a saccade's frames only once the jumped dot
    held 0.25 s, smiles and laughs open with their squint and gaze, a smiling wink's shut eye without gaze, brows, and
    lid_shut on every shut eye (closed prompts, winks, the bottom of a natural blink) and nowhere open."""
    ipd = 0.064
    for folder in folders:
        s = data.Session(folder)
        lab = [(r, s.label(r, {})) for r in s.rows]
        near = [(r, y) for r, y in lab if r["phase"] == "grid_near" and y is not None]
        for r, y in near[::25]:
            want = data.eye_direction(0.0, 0.0, r["eye"], ipd, NEAR_M)[0] * (1 if r["eye"] == "left" else -1)
            if abs(y[data.YAW] - want) > 1e-3 or want < 3.0:
                return f"a near-grid gaze label is {y[data.YAW]:.2f}°, the eye turned in to {want:.2f}°"
        grid = next(y for r, y in lab if r["phase"] == "grid" and y is not None and r["target_yaw_deg"] == "0"
                    and r["target_pitch_deg"] == "0" and r["eye"] == "left")
        if abs(grid[data.YAW] - data.eye_direction(0.0, 0.0, "left", ipd, 2.0)[0]) > 1e-3:
            return "a row without target_dist_m is not labelled at the session's distance"
    s = data.Session(folders[0])
    lab = [(r, s.label(r, {})) for r in s.rows]
    sac = [(r, y) for r, y in lab if r["phase"] == "saccade" and r["settle"] != "1"]
    t_jump = min(r["_t"] for r, _ in sac if float(r["target_yaw_deg"]) == SACCADE_JUMP[1])
    early = [y for r, y in sac if 0 <= r["_t"] - t_jump < data.SACCADE_SETTLE_S - 0.02]
    late = [y for r, y in sac if r["_t"] - t_jump >= data.SACCADE_SETTLE_S + 0.02]
    if not early or any(y is not None for y in early) or not late or any(y is None or y[data.GAZE_OK] < 0.5 for y in late):
        return "saccade frames are labelled before the jumped dot held still for 0.25 s (or not after)"
    for r, y in lab:
        if y is None or r["settle"] == "1":
            continue
        ph, eye = r["phase"], r["eye"]
        shut_step = ph in ("closed", "closed_tight") or ("wink_left" in ph and eye == "left") \
            or ("wink_right" in ph and eye == "right")
        if ph in ("smile", "laugh") and not (y[data.GAZE_OK] > 0.5 and y[data.SQUINT] == float(r["squint"]) > 0
                                             and y[data.OPEN] >= 0.8):
            return f"a {ph} frame is not labelled open with its squint and gaze"
        if ph.startswith("smile_wink") and shut_step and not (y[data.OPEN] == 0 and y[data.GAZE_OK] == 0):
            return "a smiling wink's shut eye has an openness or gaze label"
        if ph in ("brow_up", "brow_down") and y[data.BROW_UP if ph == "brow_up" else data.BROW_DOWN] != 1.0:
            return f"a {ph} frame has no brow label"
        if (y[data.LID_SHUT] == 1.0) != shut_step:
            return f"lid_shut is {y[data.LID_SHUT]} on a {ph} frame of the {eye} eye"
    sq = next((r for r, y in lab if r["phase"] == "squint" and r["settle"] != "1" and y is not None), None)
    if sq is not None:
        masked = dict(sq, gaze_valid_l="0", gaze_valid_r="0")     # recordings before 2026-12-21 say "no gaze" on squints
        on, off = s.label(masked, {}), s.label(masked, {"squint_target_gaze": False})
        if on is None or on[data.GAZE_OK] < 0.5 or off is None or off[data.GAZE_OK] > 0.5:
            return "a squint row marked 'no gaze' is not labelled with the dot's place (or squint_target_gaze False does not turn that off)"
    X, Y, _ = s.load(64, data.DEFAULT_CROP)
    bl = (Y[:, data.PHASE] == data.PHASE_ID["blink_natural"])
    if not ((Y[bl, data.LID_SHUT] == 1) == (Y[bl, data.OPEN] <= data.SHUT_OPEN)).all() or not (Y[bl, data.LID_SHUT] == 1).any():
        return "lid_shut does not mark exactly the shut frames of the natural blinks"
    return None


def check_ignored(data, folder):
    """Steps listed in a recording's ignored.json are left out when it is read, nothing else is, and a bad file leaves it whole."""
    before = data.Session(folder)
    steps = sorted({r["step_index"] for r in before.rows}, key=int)
    if len(steps) < 2:
        return "the test recording has too few steps for the ignore check"
    skip = steps[0]
    path = folder / data.IGNORED_FILE
    try:
        path.write_text(json.dumps({"categories": ["squint"], "steps": [int(skip)]}), encoding="utf-8")
        after = data.Session(folder)
        path.write_text("not json", encoding="utf-8")
        broken = data.Session(folder)
    finally:
        path.unlink()
    want = [r for r in before.rows if r["step_index"] != skip]
    if len(after.rows) != len(want) or any(r["step_index"] == skip for r in after.rows):
        return f"ignored.json left {len(after.rows)} rows, {len(want)} expected"
    if len(broken.rows) != len(before.rows) or len(data.Session(folder).rows) != len(before.rows):
        return "an unreadable or missing ignored.json changed the rows"
    return None


def check_no_eye(data, folder):
    """A no_eye frame (the headset off the face) is labelled as no pupil and no iris and nothing else: no gaze, openness or lids
    (not even a finder's), it counts in no per-recording statistic, and its settle time is not used."""
    s = data.Session(folder)
    rows = [r for r in s.rows if r["phase"] == data.NO_EYE_PHASE]
    if not rows or not any(r["settle"] == "1" for r in rows):
        return "the test recording has no no_eye prompts"
    if any(s.label(r, {}) is not None for r in rows if r["settle"] == "1"):
        return "a no_eye frame in its settle time (the headset still going off) is used"
    if data.for_stats(rows[0]):
        return "no_eye frames count in the per-recording statistics (slip alignment, crop)"
    X, Y, _ = s.load(112, data.DEFAULT_CROP)
    m = Y[:, data.PHASE] == data.PHASE_ID[data.NO_EYE_PHASE]
    want = sum(1 for r in rows if r["settle"] != "1")
    if int(m.sum()) != want or not want:
        return f"{int(m.sum())} no_eye frames loaded, {want} expected"
    import numpy as np
    n = Y[m]
    if not ((n[:, data.PUP_VIS] == 0).all() and (n[:, data.IRIS_VIS] == 0).all() and (n[:, data.GAZE_OK] == 0).all()):
        return "a no_eye frame is not labelled as no pupil, no iris and no gaze"
    if not (np.isnan(n[:, [data.YAW, data.PITCH, data.OPEN, data.SQUINT, data.WIDE, data.PUP_X, data.IRIS_X]]).all()
            and np.isnan(n[:, data.LID_UP:data.LID_SHUT + 1]).all()):
        return "a no_eye frame carries a gaze, openness, expression, pupil, iris or lid label"
    return None


def check_present_head(cv2, torch, F, train, data, model):
    """The present head: the loss pushes a no_eye frame's logit down and every other frame's up (and nothing without the head),
    and a small network learns to tell an eye from the gasket."""
    torch.manual_seed(5)
    n = 6
    y = torch.full((n, data.NCOL), float("nan"))
    y[:, data.PHASE] = float(data.PHASE_ID["grid"])
    y[:3, data.PHASE] = float(data.PHASE_ID[data.NO_EYE_PHASE])
    logit = torch.randn(n, 1, requires_grad=True)
    out = [torch.randn(n, 2, requires_grad=True), torch.randn(n, 2)] + [torch.rand(n, 1) for _ in range(5)] + [logit]
    train.loss_fn(torch, F, out, y, 20.0, dict(train.DEFAULTS, present=True)).backward()
    g = logit.grad[:, 0]
    if not ((g[:3] > 0).all() and (g[3:] < 0).all()):
        return "the present loss does not push no-eye frames down and eye frames up"
    logit.grad = None
    train.loss_fn(torch, F, out, y, 20.0, dict(train.DEFAULTS)).backward()
    if logit.grad is not None and (logit.grad != 0).any():
        return "the present output is trained without the present head being on"
    rng = np.random.default_rng(4)
    eyes = [fake_eye(cv2, rng, float(rng.integers(-15, 15)), float(rng.integers(-10, 10)), float(rng.choice([0.0, 0.5, 1.0])), bool(k % 2)) for k in range(24)]
    gaskets = [fake_gasket(cv2, rng) for _ in range(24)]
    imgs = eyes + gaskets
    ids = [float(k % 2) for k in range(24)] * 2
    u8 = np.stack([data.prep_eye(g, "right" if i else "left", 112, data.DEFAULT_CROP["right" if i else "left"]) for g, i in zip(imgs, ids)])
    x = torch.from_numpy(data.to_input(u8, ids))
    t = torch.full((48, data.NCOL), float("nan"))
    t[:, data.PHASE] = float(data.PHASE_ID["grid"])
    t[24:, data.PHASE] = float(data.PHASE_ID[data.NO_EYE_PHASE])
    net = model.EyeNet(size=112, width=8, present=True)
    opt = torch.optim.Adam(net.parameters(), lr=3e-3)
    cfg = dict(train.DEFAULTS, present=True)
    for _ in range(40):
        loss = train.loss_fn(torch, F, net(x), t, 20.0, cfg)
        opt.zero_grad()
        loss.backward()
        opt.step()
    net.eval()
    with torch.no_grad():
        p = net(x)[-1][:, 0]
    if not ((p[:24] > 0).float().mean() >= 0.9 and (p[24:] <= 0).float().mean() >= 0.9):
        return f"a small network did not learn eye against gasket (eyes read as there {(p[:24] > 0).float().mean():.2f}, gaskets as not {(p[24:] <= 0).float().mean():.2f})"
    return None


def check_head_losses(torch, F, train, data):
    """The iris and lid losses only touch labelled frames: no gradient on an image without the label (or an unknown lid
    point), the position only where the iris is visible, its visibility wherever it is labelled."""
    torch.manual_seed(9)
    n = 8
    y = torch.full((n, data.NCOL), float("nan"))
    y[:, data.EYE], y[:, data.GAZE_OK] = 0.0, 0.0
    y[:, data.IRIS_W] = y[:, data.LID_W] = 1.0
    y[:4, data.IRIS_X:data.IRIS_R + 1] = torch.rand(4, 3)
    y[:4, data.IRIS_VIS] = 1.0
    y[4:6, data.IRIS_VIS] = 0.0
    y[:3, data.LID_W] = data.AUTO_W
    for k in data.LID_AT[:3]:
        y[:3, data.LID_UP + k] = torch.rand(3)
    y[0, data.LID_LO + data.LID_AT[4]] = 0.7
    y[6, data.LID_SHUT] = 1.0                       # a shut eye without a lid curve: only the gap at the centre counts
    y[:2, data.BROW_UP] = 1.0
    y[2, data.BROW_DOWN] = 0.0
    iris = torch.randn(n, 4, requires_grad=True)
    lid = torch.randn(n, 10, requires_grad=True)
    brows = [torch.rand(n, 1, requires_grad=True) for _ in range(2)]
    out = [torch.randn(n, 2), torch.randn(n, 2)] + [torch.rand(n, 1) for _ in range(3)] + brows + [iris, lid]
    cfg = dict(train.DEFAULTS, iris=True, lid=True)
    train.loss_fn(torch, F, out, y, 20.0, cfg).backward()
    gi, gl = iris.grad, lid.grad
    want_l = torch.zeros(n, 10, dtype=torch.bool)
    want_l[:3, :3] = True
    want_l[0, 9] = True
    centre = list(data.LID_CENTRE)
    for c in centre:
        want_l[6, c] = want_l[6, 5 + c] = True
    if not ((gi[:4, :3] != 0).all() and (gi[4:, :3] == 0).all() and (gi[:6, 3] != 0).all() and (gi[6:] == 0).all()):
        return "the iris loss reaches frames (or parts) without an iris label"
    if not torch.equal(gl != 0, want_l):
        return "the lid loss reaches lid points without a label (or misses a shut eye's centre gap)"
    if not torch.allclose(gl[6, centre], -gl[6, [5 + c for c in centre]]):
        return "a shut eye's lid loss moves the lids' position, not only their gap"
    gu, gd = brows[0].grad[:, 0], brows[1].grad[:, 0]
    if not ((gu[:2] != 0).all() and (gu[2:] == 0).all() and gd[2] != 0 and (gd[torch.arange(n) != 2] == 0).all()):
        return "the brow losses don't follow the brow labels"
    return None


def check_augment_moves_shapes(torch, F, train, data):
    """Through the training augmentation, a disc's radius changes as slip_scale says (within 0.6 px) and an edge drawn
    along a lid curve lands where regrid_lids samples the moved curve: median within 0.75 px, 80 % within 1.5 px (the
    exposure and blur move a thresholded edge a little, and a dark band on the edge moves it a lot)."""
    torch.manual_seed(6)
    n, s = 16, 112
    ys, xs = torch.meshgrid(torch.arange(s).float() + 0.5, torch.arange(s).float() + 0.5, indexing="ij")
    p = torch.rand(n, 2) * 0.4 + 0.3
    x = 0.2 + 0.7 * (((xs - p[:, 0, None, None] * s) ** 2 + (ys - p[:, 1, None, None] * s) ** 2) < 100).float()
    out, theta = train.augment(torch, F, x.unsqueeze(1), 1.0)
    sc = train.slip_scale(torch, theta)
    for i in range(n):
        img = out[i, 0]
        thr = 0.5 * (img.median() + img.max())
        r = float(torch.sqrt((img > thr).float().sum() / math.pi))
        if abs(r - 10 * float(sc[i])) > 0.6:
            return f"augmentation made a 10 px disc {r:.2f} px, slip_scale says {10 * float(sc[i]):.2f}"
    fu = torch.tensor(data.LID_FINE_U)
    a = torch.rand(n, 1) * 0.2 + 0.35
    curve = lambda u: a + 0.6 * (u - 0.5) ** 2                     # noqa: E731
    x = 0.2 + 0.7 * (ys.unsqueeze(0) > curve(xs[0].unsqueeze(0) / s).unsqueeze(1) * s).float()
    out, theta = train.augment(torch, F, x.unsqueeze(1), 1.0)
    moved = train.regrid_lids(torch, curve(fu.unsqueeze(0)).float(), theta) * s
    errs = []
    for i in range(n):
        img = out[i, 0]
        thr = 0.5 * (torch.quantile(img, 0.1) + torch.quantile(img, 0.9))
        for j, u in enumerate(data.LID_FINE_U):
            if not torch.isfinite(moved[i, j]) or not 0.1 < u < 0.9:
                continue
            c = min(int(u * s), s - 1)
            col = img[:, c]
            above = torch.nonzero(col > thr)
            if not len(above) or int(above[0]) == 0:
                continue
            r = int(above[0])
            edge = (r - 0.5) + float((thr - col[r - 1]) / (col[r] - col[r - 1]))
            errs.append(abs(edge - float(moved[i, j])))
    if len(errs) < 0.5 * n * 9:
        return f"only {len(errs)} moved lid points could be checked"
    errs = np.array(errs)
    if np.median(errs) > 0.75 or np.mean(errs <= 1.5) < 0.8:
        return (f"augmentation moved the lid edges {np.median(errs):.2f} px (median) from where regrid_lids says, "
                f"{np.mean(errs <= 1.5):.0%} within 1.5 px")
    return None


def check_augment_moves_pupils(torch, F, train):
    """A bright dot through the training augmentation lands where move_pupils says (within 1.5 px)."""
    torch.manual_seed(5)
    n, s = 16, 112
    p = torch.rand(n, 2) * 0.5 + 0.25
    ys, xs = torch.meshgrid(torch.arange(s).float() + 0.5, torch.arange(s).float() + 0.5, indexing="ij")
    x = 0.2 + 0.7 * (((xs - p[:, 0, None, None] * s) ** 2 + (ys - p[:, 1, None, None] * s) ** 2) < 9).float()
    out, theta = train.augment(torch, F, x.unsqueeze(1), 1.0)
    moved = train.move_pupils(torch, p, theta) * s
    for i in range(n):
        img = out[i, 0]
        wgt = (img - img.median()).clamp_min(0) * (img > img.median() + 0.5 * (img.max() - img.median()))
        c = torch.stack([(wgt * xs).sum(), (wgt * ys).sum()]) / wgt.sum()
        if float((c - moved[i]).norm()) > 1.5:
            return f"augmentation moved a pupil to {c.tolist()}, move_pupils says {moved[i].tolist()}"
    return None


def check_gaze_weights(torch, F, train):
    """gaze_weights caps a spot that holds most of the gaze at GAZE_CAP_MULT times the 90th-percentile spot and leaves
    the rest at 1; with all weights 1 the gaze loss is the old one (half the mean nll, 10 times the mean smooth L1)."""
    rng = np.random.default_rng(7)
    spots = [(y, p) for y in range(-25, 26, 5) for p in range(-20, 21, 5) if (y, p) != (0, 0)]
    Y = np.full((1000 + 10 * len(spots) + 50, 14), np.nan, np.float32)
    Y[:, 6] = 1.0
    Y[:1000, :2] = rng.uniform(0.2, 2.3, (1000, 2))                      # the centre prompts, all in one spot
    Y[1000:1000 + 10 * len(spots), :2] = np.repeat(np.array(spots, np.float32) + 1.0, 10, axis=0)
    Y[-50:, 6] = 0.0                                                     # no gaze label
    w = np.full(len(Y), 1.0 / len(Y))
    gw = train.gaze_weights(Y, w)
    share = lambda m: float((w * gw)[m].sum() / (w * gw)[Y[:, 6] > 0.5].sum())  # noqa: E731
    centre, other = np.arange(len(Y)) < 1000, (np.arange(len(Y)) >= 1000) & (Y[:, 6] > 0.5)
    want = train.GAZE_CAP_MULT * 10 / (1000 + 10 * len(spots))           # every other spot is the 90th percentile
    got = float((w * gw)[centre].sum() / w[Y[:, 6] > 0.5].sum())
    if not (np.allclose(gw[centre], gw[0]) and gw[0] < 0.1 and abs(got - want) < 1e-6 and (gw[other] == 1).all()
            and (gw[-50:] == 1).all()):
        return f"gaze_weights: the centre spot kept {share(centre):.0%} of the gaze (weight {gw[0]:.3f}), others {gw[other].min():.3f}"
    torch.manual_seed(3)
    n = 64
    out = [torch.randn(n, 2), torch.randn(n, 2) * 0.3] + [torch.rand(n, 1) for _ in range(5)]
    y = torch.full((n, 14), float("nan"))
    y[:, :2] = torch.randn(n, 2) * 15
    y[:, 6] = (torch.rand(n) > 0.2).float()
    y[:, 2] = torch.rand(n)
    a = train.loss_fn(torch, F, out, y, 30.0)
    b = train.loss_fn(torch, F, out, y, 30.0, gw=torch.ones(n))
    gm = y[:, 6] > 0.5
    g, t, lv = out[0][gm], y[gm, :2] / 30.0, out[1][gm]
    old = 0.5 * (0.5 * ((g - t) ** 2 * torch.exp(-lv) + lv)).mean() + 10.0 * F.smooth_l1_loss(g, t, beta=0.05) \
        + 3.0 * F.smooth_l1_loss(out[2][:, 0], y[:, 2], beta=0.1)
    if not (abs(float(a - old)) < 1e-5 and abs(float(b - old)) < 1e-5):
        return f"the gaze loss with all weights 1 is {float(a):.6f} / {float(b):.6f}, before it was {float(old):.6f}"
    return None


def slip_scene(cv2, rng, dx, dy, openness=1.0):
    """A synthetic eye picture with the face moved by (dx, dy) px and two camera-fixed LED spots that stay put."""
    from . import slip
    face = np.minimum(fake_eye(cv2, np.random.default_rng(7), 0, 0, openness, False), 180)   # only the LEDs saturate
    img = slip.shift(face, dx, dy)
    img = cv2.add(img, (rng.random(img.shape) * 12).astype(np.uint8))
    cv2.circle(img, (40, 150), 5, 255, -1)
    cv2.circle(img, (160, 30), 4, 255, -1)
    return img


def check_slip(cv2, data):
    """slip.Reference finds a face shift (within 1 px) past fixed LED spots; SlipFollower settles on a held slip and ignores
    closed eyes and pictures that don't match; prep_eye with an offset equals the crop moved by it and kept inside the
    frame (crop_rect)."""
    from . import slip
    rng = np.random.default_rng(11)
    ref = slip.Reference(np.mean([slip_scene(cv2, rng, 0, 0).astype(np.float32) for _ in range(8)], 0))
    for dx, dy in ((0, 0), (20, 0), (-20, 0), (0, 20), (0, -20), (13, -7), (-17, 19), (5, 11)):
        mean = np.mean([slip_scene(cv2, rng, dx, dy).astype(np.float32) for _ in range(4)], 0)
        mx, my, peak = ref.measure(mean)
        if abs(mx - dx) > 1 or abs(my - dy) > 1 or peak < slip.PEAK_MIN:
            return f"slip measure: a shift of ({dx}, {dy}) px read as ({mx:+.1f}, {my:+.1f}) (match {peak:.2f})"
    back = slip.Reference.from_json(json.loads(json.dumps(ref.to_json())))
    if back is None or back.to_json() != ref.to_json():
        return "slip reference does not survive to_json / from_json"
    f = slip.SlipFollower(ref)
    t = 0.0
    noise = [(rng.random((200, 200)) * 255).astype(np.uint8) for _ in range(4)]
    for k in range(60):                      # 2 s of pictures that match nothing, eye open: no move
        f.feed(noise[k % 4], 1.0, t)
        t += 1 / 30
    if f.offset != (0, 0) or f.target is not None:
        return f"slip follower moved on pictures that don't match (offset {f.offset})"
    shut = slip_scene(cv2, rng, -18, 18, openness=0.0)
    held = [slip_scene(cv2, rng, 12, -8) for _ in range(4)]
    for k in range(180):                     # 6 s of a held slip, every third frame a closed eye moved elsewhere
        if k % 3 == 2:
            f.feed(shut, 0.1, t)
        else:
            f.feed(held[k % 4], 1.0, t)
        t += 1 / 30
    ox, oy = f.offset
    if np.hypot(ox - 12, oy + 8) > slip.DEADBAND_PX + 0.5:
        return f"slip follower settled at {f.offset}, not near the held slip (12, -8)"
    frame = (rng.random((200, 200)) * 255).astype(np.uint8)
    for rect in (data.DEFAULT_CROP["left"], data.DEFAULT_CROP["right"]):
        cw, ch = data.crop_px(rect, 200, 200)[2:]
        for ox, oy in ((0, 0), (5, -3), (-90, 0), (0, 160), (-150, -150), (200, 7)):
            x, y, w, h = data.crop_rect(rect, 200, 200, (ox, oy))
            if not (0 <= x and x + w <= 200 and 0 <= y and y + h <= 200 and (w, h) == (cw, ch)):
                return f"crop_rect with offset ({ox}, {oy}) is ({x}, {y}, {w}, {h}): not the crop's size inside the frame"
            want = cv2.resize(frame[y:y + h, x:x + w], (64, 64), interpolation=cv2.INTER_AREA)
            got = data.prep_eye(frame, "left", 64, rect, offset=(ox, oy))
            if not np.array_equal(got, want):
                return f"prep_eye with offset ({ox}, {oy}) is not the crop_rect crop of the frame"
    return None


def main():
    tmp = Path(tempfile.mkdtemp(prefix="dae_eye_selftest_"))
    try:
        try:
            import cv2
            import onnxruntime as ort
            import torch
        except ImportError as exc:
            print(f"FAIL: {exc.name} is not installed")
            return 1
        print(f"torch {torch.__version__}, CUDA available: {torch.cuda.is_available()}"
              + (f" ({torch.cuda.get_device_name(0)})" if torch.cuda.is_available() else ""), flush=True)
        # the headset-off frames are only in the newest recording, the one the held-out pass tests on: the present head must still be trained
        made = [write_session(cv2, tmp / "sessions" / f"2026-01-0{i + 1}_00-00-00", seed=i, off_dot=i == 1, no_eye=i == 1) for i in range(2)]
        from . import data, export, model, slip, train
        first = tmp / "sessions" / "2026-01-01_00-00-00"
        F = torch.nn.functional
        why = check_slip(cv2, data) \
            or check_marks(data, first, made[0][0]) \
            or check_blinks(data, first, made[0][1]) \
            or check_shapes(data, first, made[0][3]) \
            or check_slip_push_left_out(data, slip, first, made[0][3]) \
            or check_new_labels(data, [first, tmp / "sessions" / "2026-01-02_00-00-00"]) \
            or check_ignored(data, first) \
            or check_no_eye(data, tmp / "sessions" / "2026-01-02_00-00-00") \
            or check_present_head(cv2, torch, F, train, data, model) \
            or check_augment_moves_pupils(torch, F, train) \
            or check_augment_moves_shapes(torch, F, train, data) \
            or check_head_losses(torch, F, train, data) \
            or check_gaze_weights(torch, F, train)
        if why:
            print(f"FAIL: {why}")
            return 1
        t0 = time.perf_counter()
        rc = train.main(["--data", str(tmp / "sessions"), "--out", str(tmp / "model"), "--epochs", "2", "--batch-size", "64",
                         "--fresh", "--crop", "default"])
        if rc != 0 or not (tmp / "model" / "model.onnx").exists():
            print(f"FAIL: training did not produce model.onnx (exit code {rc})")
            return 1
        print(f"trained 2 rounds in {time.perf_counter() - t0:.1f}s", flush=True)
        meta = json.loads((tmp / "model" / "model_meta.json").read_text(encoding="utf-8"))
        if meta.get("format") != "dae-eye" or meta.get("version") != 3.3 or "crop" not in meta:
            print(f"FAIL: model_meta.json is not dae-eye v3.3 (version {meta.get('version')})")
            return 1
        outs = meta.get("outputs", {})
        if meta.get("pupil_output") is not True or outs.get("pupil") != [3]:
            print("FAIL: the pupil marks did not give a pupil output (model_meta.json v3.1)")
            return 1
        if meta.get("iris_output") is not True or meta.get("lid_output") is not True or outs.get("iris") != [4] \
                or outs.get("lid_curve") != [10] or meta.get("lid_u") != list(data.LID_U):
            print("FAIL: the iris and lid labels did not give the iris and lid_curve outputs (model_meta.json v3.2)")
            return 1
        if meta.get("present_output") is not True or outs.get("present") != [1]:
            print("FAIL: the no_eye frames did not give a present output (model_meta.json v3.3)")
            return 1
        # the newest recording is held out whole when there are two full ones: the headset-off frames only it holds must still train the head
        data.FULL_MIN_ROWS = 1000
        try:
            rc2 = train.main(["--data", str(tmp / "sessions"), "--out", str(tmp / "model_val"), "--epochs", "2", "--batch-size", "64",
                              "--fresh", "--crop", "default", "--heldout-only"])
        finally:
            data.FULL_MIN_ROWS = 15000
        meta2 = json.loads((tmp / "model_val" / "model_meta.json").read_text(encoding="utf-8")) if rc2 == 0 and (tmp / "model_val" / "model_meta.json").exists() else {}
        if (meta2.get("validation") or {}).get("kind") != "session" or meta2.get("present_output") is not True:
            print(f"FAIL: with the newest recording held out whole ({(meta2.get('validation') or {}).get('kind')}), the headset-off frames only it holds did not train the present head")
            return 1
        held = meta.get("heldout", {})
        if held.get("present_eye") is None or held.get("present_none") is None or not held.get("present_none_frames"):
            print("FAIL: the held-out scores lack the present head's (eye frames read as there, no-eye frames as not)")
            return 1
        if held.get("slip_err_deg") is None or not held.get("iris_frames") or not held.get("lid_frames") \
                or held.get("iris_err_px") is None or held.get("lid_err_px") is None:
            print("FAIL: the held-out scores lack slip_err_deg or the iris and lid errors")
            return 1
        if held.get("near_err_deg") is None or held.get("bright_err_deg") is None or "saccade_err_deg" not in held \
                or "smile_openness_err" not in held or held.get("lid_shut_gap_px") is None:
            print("FAIL: the held-out scores lack the near, bright, saccade, smile or shut-lid numbers")
            return 1
        lids = held.get("openness_from_lids") or {}
        if not all(isinstance(lids.get(g), dict) and lids[g].get("frames") for g in ("blinks", "all")) \
                or lids["all"].get("lid_err") is None or lids["all"].get("head_err") is None:
            print(f"FAIL: the held-out report lacks openness from the lid curves next to the openness output ({lids})")
            return 1
        from .slip import Reference
        refs = meta.get("slip_reference") or {}
        if set(refs) != {"left", "right"} or any(Reference.from_json(refs[e]) is None
                                                 or Reference.from_json(refs[e]).to_json() != refs[e] for e in refs):
            print("FAIL: model_meta.json has no usable slip_reference for both eyes")
            return 1
        if set(meta.get("slip_offsets") or {}) != {"2026-01-01_00-00-00", "2026-01-02_00-00-00"}:
            print("FAIL: model_meta.json slip_offsets does not list both recordings")
            return 1
        left_out = {(p["session"], p["step"], p["eye"]) for p in meta.get("left_out_prompts", [])}
        if left_out != {("2026-01-02_00-00-00", made[1][2], e) for e in ("left", "right")}:
            print(f"FAIL: the screening should leave out exactly the off-dot prompt {made[1][2]}, both eyes; it left out "
                  f"{sorted(left_out)}")
            return 1
        from .data import prep_eye, to_input
        size = meta["input_size"]
        o = ort.SessionOptions()
        o.intra_op_num_threads = 1
        sess = ort.InferenceSession(str(tmp / "model" / "model.onnx"), o, providers=["CPUExecutionProvider"])
        rng = np.random.default_rng(3)
        imgs = [fake_eye(cv2, rng, 5, 5, 1.0, False), fake_eye(cv2, rng, -5, 5, 1.0, True)]
        u8 = np.stack([prep_eye(g, e, size, meta["crop"][e]) for g, e in zip(imgs, ("left", "right"))])
        x = to_input(u8, [0.0, 1.0])
        out = sess.run(None, {"input": x})
        names = [n.name for n in sess.get_outputs()]
        if names != model.OUTPUTS + [model.PUPIL_OUTPUT, model.IRIS_OUTPUT, model.LID_OUTPUT, model.PRESENT_OUTPUT] or out[0].shape != (2, 2) \
                or out[7].shape != (2, 3) or out[8].shape != (2, 4) or out[9].shape != (2, 10) or out[10].shape != (2, 1):
            print(f"FAIL: the model's outputs are not the expected ones ({names})")
            return 1
        if not all(np.isfinite(a).all() for a in out):
            print("FAIL: the model gives non-finite outputs")
            return 1
        one = sess.run(None, {"input": x[:1]})
        if not all(np.allclose(a, b[:1], atol=1e-4) for a, b in zip(one, out)):
            print("FAIL: batch of 1 and batch of 2 disagree")
            return 1
        # the same recordings without the finders' labels (only two marked shapes): the pupil head alone, v3.1 as before
        old = train.Trainer(train.parser().parse_args(["--data", str(tmp / "sessions"), "--out", str(tmp / "old"),
                                                       "--crop", "default", "--screen", "off", "--auto-labels", "off", "--present", "off"]))
        if not old.load() or not old.cfg["pupil"] or old.cfg["iris"] or old.cfg["lid"]:
            print("FAIL: without labels_auto.json the trainer should train the pupil head only")
            return 1
        cfg = dict(old.cfg, width=8)
        v31 = export.export(model.build(cfg), tmp / "v31", cfg, data.DEFAULT_CROP, (200, 200), {}, {})
        names31 = [n.name for n in ort.InferenceSession(str(tmp / "v31" / "model.onnx"),
                                                        providers=["CPUExecutionProvider"]).get_outputs()]
        if v31.get("version") != 3 or v31.get("pupil_output") is not True or v31.get("iris_output") or v31.get("lid_output") \
                or names31 != model.OUTPUTS + [model.PUPIL_OUTPUT]:
            print("FAIL: a model with only the pupil head does not export as v3.1")
            return 1
        # without pupil marks the model is plain v3: the same seven outputs
        cfg = {"size": size, "width": 8, "depth": 1}
        plain = export.export(model.build(cfg), tmp / "plain", cfg, data.DEFAULT_CROP, (200, 200), {}, {})
        pnames = [n.name for n in ort.InferenceSession(str(tmp / "plain" / "model.onnx"),
                                                       providers=["CPUExecutionProvider"]).get_outputs()]
        if plain.get("pupil_output") is not False or "pupil" in plain["outputs"] or pnames != model.OUTPUTS \
                or plain.get("version") != 3:
            print("FAIL: a model without a pupil head does not export as plain v3")
            return 1
        for _ in range(10):
            sess.run(None, {"input": x})
        t0 = time.perf_counter()
        for _ in range(50):
            sess.run(None, {"input": x})
        print(f"live model speed: {(time.perf_counter() - t0) / 50 * 1000:.1f} ms per frame pair")
        print("PASS")
        return 0
    except Exception as exc:  # anything unexpected is a failed self-test, with the reason
        print(f"FAIL: {type(exc).__name__}: {exc}")
        return 1
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
