# The app eye tracking: recordings to training samples, and the live preprocessing reference (model format "dae-eye" v3).
# Based on ideas from Dream Air Eye Tracking by Venti FBT LLC (its recording format and dataset.py), used with the author's
# permission; this is the app's own implementation.
"""Reads recording sessions (labels.csv, left.bin, right.bin, meta.json) and turns them into training samples.

Each eye image is one sample. The right eye is mirrored so both eyes look like a left eye (one shared network); its yaw
label is mirrored with it, and a second input channel says which eye it is. Before resizing, each eye is cropped to the
eye-region rectangle of the model (model_meta.json "crop"), so the eye fills more of the network input.

Labels per sample (float32, NaN = unknown):
    0 yaw, 1 pitch      per-eye gaze, degrees (right eye: mirrored yaw)
    2 openness          1 relaxed open .. 0 shut
    3 squint, 4 wide    0..1
    5 eye               0 left, 1 right
    6 gaze_ok           1 when the eye looks at the dot
    7 phase id          index into PHASES
    8 brow_up, 9 brow_down
    10 onset            1 for a wink prompt's settle time (see WINK_ONSET_S)
    11 pupil_x, 12 pupil_y   where the pupil is in the network input (after the crop and the right eye's mirror), 0..1
                        from the left or top edge; NaN unless a mark (or a mark propagated to this frame) says so
    13 pupil_visible    1 visible, 0 closed or hidden, NaN unknown
    14 pupil_weight     how much the pupil label counts (1 a mark or a step, AUTO_W a finder's label)
    15 iris_x, 16 iris_y, 17 iris_r   the iris circle in the network input like the pupil; r as a fraction of the input width
    18 iris_visible, 19 iris_weight   as the pupil's
    20 lid_weight       how much the lid curves count
    21..33 upper lid, 34..46 lower lid   v of the lid at u = LID_FINE_U in the network input (after the mirror), NaN where
                        the lid isn't known; the model's lid_curve output is the five at LID_U (LID_AT of these)
    47 lid_shut         1 where the step (or a blink's bottom, or a "closed" mark) says the eye is shut: the lids meet, the
                        lid head's gap (lower minus upper at LID_CENTRE) is trained to 0 there, positions free; NaN unknown
The labels are the recording's own (each prompt step states openness, squint, wide and whether the gaze counts). Sessions
from before the app's labelled protocol (meta.json config "label_version" under LABEL_VERSION) lack some of them, so two
rules fill them in, for those sessions only:
  - squint prompts get an openness label (SQUINT_OPEN at full squint), so a squint is never learnt as a closed eye;
  - a wink keeps the open eye at 1 from WINK_ONSET_S into the prompt (the prompt's settle time included), so the start of
    a wink, where the other eye is closing, teaches the open eye to stay open.

Pupil labels come from the user's hand marks (labels_manual.json in the session folder, see read_marks), spread to the
frames around each mark (Session.pupil_targets), plus "not visible" wherever the step says the eye is shut. Iris and lid
labels come from the hand-marked shapes (labels_manual.json "iris", "eye_outline": their own frame only) and from the app's
classical finders (labels_auto.json, written by the app before training: confident finds only, counted AUTO_W as much).
"""
import csv
import json
import math
from pathlib import Path

import cv2
import numpy as np

from . import slip

NAN = float("nan")
YAW, PITCH, OPEN, SQUINT, WIDE, EYE, GAZE_OK, PHASE, BROW_UP, BROW_DOWN, ONSET, PUP_X, PUP_Y, PUP_VIS = range(14)
PUP_W, IRIS_X, IRIS_Y, IRIS_R, IRIS_VIS, IRIS_W, LID_W = range(14, 21)
# the lid curves: v sampled at these u's (the five of the model's lid_curve output among them), so the augmentation can
# move a curve and sample it again at the same u's (train.regrid_lids)
LID_U = (0.2, 0.35, 0.5, 0.65, 0.8)
LID_FINE_U = tuple(round(0.05 + 0.075 * i, 6) for i in range(13))
LID_AT = tuple(LID_FINE_U.index(u) for u in LID_U)
LID_CENTRE = (1, 2, 3)  # the lid_curve u's (of LID_U) where a shut eye's lids meet and where the gap measures openness
LID_UP = 21
LID_LO = LID_UP + len(LID_FINE_U)
LID_SHUT = LID_LO + len(LID_FINE_U)
NCOL = LID_SHUT + 1
PHASES = ["other", "grid", "grid_check", "pursuit", "open_relaxed", "closed", "closed_tight", "half_closed",
          "wink_left", "wink_right", "look_down_open", "look_up_open", "squint", "wide", "brow_up", "brow_down",
          "slow_blink", "slow_squint", "slow_wide", "slow_brow", "blink_natural", "play", "grid_edge", "lid_75", "lid_25",
          "grid_inner", "slip_push", "wink_left_tilt", "wink_right_tilt",
          "smile", "laugh", "smile_wink_left", "smile_wink_right", "grid_bright", "grid_near", "saccade", "no_eye"]
PHASE_ID = {p: i for i, p in enumerate(PHASES)}
# no_eye: the headset is off the face and the camera sees its gasket, headband or the room. No eye is there: nothing is
# labelled but "no pupil, no iris" and, for the model's present output (model.PRESENT_OUTPUT), "no eye". Every other
# frame of every recording is an eye (a shut eye too), so its present label is 1.
NO_EYE_PHASE = "no_eye"
# saccade: the dot jumps within the prompt; a frame is labelled only once the dot has held still this long
SACCADE_PHASES = ("saccade",)
SACCADE_SETTLE_S = 0.25
# slip_push: the user pushes the headset around while looking at a dot, so the face moves within the recording. It trains
# gaze (the label stays the dot while the picture moves) but stays out of every per-recording statistic: the slip
# alignment's mean picture, the automatic crop, the natural-blink labels and the screening.
STATS_EXCLUDE = frozenset({"slip_push", NO_EYE_PHASE})


def for_stats(row):
    """The row may go into per-recording statistics (not a slip_push frame)."""
    return row.get("phase") not in STATS_EXCLUDE


FIXATION = (PHASE_ID["grid"], PHASE_ID["grid_check"], PHASE_ID["grid_edge"], PHASE_ID["grid_inner"],
            PHASE_ID["grid_bright"], PHASE_ID["grid_near"])
LABEL_VERSION = 2       # sessions at this meta.json config "label_version" or later carry every label in their steps

# squint prompts whose gaze counts even where the recording marks the gaze invalid (opts "squint_target_gaze"): the eye is
# squinted but looks at the dot, and the model has to read where (a hard squint is where the live gaze used to freeze)
SQUINT_GAZE_PHASES = ("squint", "slow_squint")
SQUINT_OPEN = 0.6       # openness of a full squint: EyeCalibration.SquintFloorMin, well above the 0.35 blink threshold
WINK_ONSET_S = 1.5      # a wink prompt's open eye counts as open from this long after the prompt starts
MAX_GAZE_DEG = 40.0     # gaze labels beyond this on either axis are dropped (head turned away from a world-fixed dot)
EYES = ("left", "right")
# eye-region crop, normalised [x0, y0, x1, y1] of the camera frame (unmirrored): the eye sits in the upper half, on the
# outer side of each camera (the Dream Air's cameras look up from below the eyes)
DEFAULT_CROP = {"left": (0.0, 0.0, 0.68, 0.68), "right": (0.32, 0.0, 1.0, 0.68)}
FULL_CROP = {"left": (0.0, 0.0, 1.0, 1.0), "right": (0.0, 0.0, 1.0, 1.0)}

# pupil marks (labels_manual.json): how one mark is spread to the frames around it
MANUAL_FILE = "labels_manual.json"
# steps the user chose to leave out of training (the app's Recordings window and category rows): {"categories": [...], "steps": [step_index, ...]}
FULL_MIN_ROWS = 15000     # held-out frames a recording needs to count as a full one (the self-test lowers it)
IGNORED_FILE = "ignored.json"


def read_ignored(path):
    """The step indexes of a recording that training must not use (ignored.json); an empty set without the file or when it is unreadable."""
    try:
        d = json.loads(Path(path).read_text(encoding="utf-8"))
        return {str(int(i)) for i in d.get("steps") or []}
    except (OSError, ValueError, TypeError, AttributeError):
        return set()
PUPIL_FIXATION = ("grid", "grid_check", "grid_edge", "grid_inner", "look_up_open", "look_down_open", "grid_bright",
                  "grid_near")   # one mark labels its step
PUPIL_PURSUIT = ("pursuit",)          # marks are interpolated in time
PROPAGATE_S = 3.0       # fixation: a mark labels the frames of its step (after the settle) up to this far from it in time
PURSUIT_GAP_S = 1.0     # pursuit: two marks at most this far apart are interpolated
MOVE_PX = 3.0           # a frame whose pupil sits more than this (camera px) from where the mark says is dropped (a saccade)
MATCH_MIN = 0.6         # ... and so is one whose eye patch no longer matches the marked frame's (a blink, the lid)
SHUT_OPEN = 0.1         # a step that labels the eye this shut (or less) has no visible pupil (nor iris)

# classical-finder labels (labels_auto.json, the app's EyeAutoLabels): used where no mark or step says otherwise
AUTO_FILE = "labels_auto.json"
AUTO_VERSION = 2
AUTO_CONF = 0.5         # a find below this confidence is not used (EyePupil.ConfidentAt)
AUTO_W = 0.3            # a finder's label counts this much of a hand mark's
LID_V_RANGE = (-0.5, 1.5)   # a lid sample further out of the input than this is dropped (a stray find)

# natural blinks (blink_natural prompts carry no openness label): found in the images, see Session.blink_targets
BLINK_PHASES = ("blink_natural",)
BLINK_SIZE = 64         # the eye crop is compared at this size
BLINK_MAX_S = 0.6       # a longer change is no blink (a look away, a held closure): left unlabelled
BLINK_EDGE = 3          # frames this close to a blink but under the threshold are left unlabelled (the lid moving)
BLINK_MIN_RISE = 8.0    # a prompt's typical blink must change the image at least this much (0..255) over its open frames
BLINK_GAZE_OPEN = 0.6   # a blink frame under this openness has no gaze label


# ----------------------------------------------------------------------------------------------- live preprocessing
def crop_px(rect, width, height):
    """Normalised [x0, y0, x1, y1] -> pixel (x, y, w, h): each edge floor(v * size + 0.5), clamped, at least 1 pixel."""
    def edge(v, n):
        return min(max(int(math.floor(v * n + 0.5)), 0), n)
    x0, y0 = min(edge(rect[0], width), width - 1), min(edge(rect[1], height), height - 1)
    x1, y1 = max(edge(rect[2], width), x0 + 1), max(edge(rect[3], height), y0 + 1)
    return x0, y0, x1 - x0, y1 - y0


def crop_rect(rect, width, height, offset=None):
    """The crop in pixels (x, y, w, h) moved by offset (whole camera px (dx, dy): where the face slipped to,
    slip.SlipFollower), then slid back inside the frame where the move would reach past its edges (same size). The
    image (prep_eye) and the pupil labels use this one rectangle; EyeInputSpec.CropRect is the same in the app."""
    x, y, w, h = crop_px(rect, width, height)
    if offset:
        x = min(max(x + int(round(offset[0])), 0), width - w)
        y = min(max(y + int(round(offset[1])), 0), height - h)
    return x, y, w, h


def prep_eye(gray, eye, size, rect=None, mirror=True, offset=None):
    """Camera frame (uint8 H x W, grey) -> size x size uint8: crop to rect (None = whole frame) moved by offset and kept
    inside the frame (crop_rect), resize with cv2.INTER_AREA (a crop that isn't square is stretched to the square),
    then mirror the right eye. Same in training and live."""
    if rect is not None:
        x, y, w, h = crop_rect(rect, gray.shape[1], gray.shape[0], offset)
        gray = gray[y:y + h, x:x + w]
    img = cv2.resize(np.ascontiguousarray(gray), (size, size), interpolation=cv2.INTER_AREA)
    if mirror and eye == "right":
        img = img[:, ::-1]
    return np.ascontiguousarray(img)


def normalise(u8):
    """uint8 [..., H, W] -> float32, per image (x - mean) / max(std, 4) (numpy float32 mean and population std)."""
    x = u8.astype(np.float32)
    m = x.mean(axis=(-2, -1), keepdims=True)
    s = x.std(axis=(-2, -1), keepdims=True)
    return (x - m) / np.maximum(s, np.float32(4.0))


def to_input(u8_batch, eye_ids):
    """uint8 [N, H, W] + eye ids [N] (0 left, 1 right) -> float32 [N, 2, H, W] network input."""
    x = normalise(u8_batch)
    e = np.broadcast_to(np.asarray(eye_ids, np.float32)[:, None, None], x.shape)
    return np.ascontiguousarray(np.stack([x, e], axis=1), dtype=np.float32)


# ----------------------------------------------------------------------------------------------- labels
def eye_direction(yaw_deg, pitch_deg, eye, ipd_m, dist_m):
    """A dot given as a direction from the head centre, on a flat panel dist_m ahead, seen from one eye."""
    y, p = math.radians(yaw_deg), math.radians(pitch_deg)
    r = dist_m / max(math.cos(y) * math.cos(p), 0.2)
    x, h, z = r * math.cos(p) * math.sin(y), r * math.sin(p), r * math.cos(p) * math.cos(y)
    dx = x - (-ipd_m / 2 if eye == "left" else ipd_m / 2)
    return math.degrees(math.atan2(dx, z)), math.degrees(math.atan2(h, math.hypot(dx, z)))


def _num(v):
    try:
        return float(v) if v not in ("", None) else NAN
    except ValueError:
        return NAN


def _key(row):
    try:
        return int(row["frame_id"]), row["eye"]
    except (KeyError, TypeError, ValueError):
        return None


def read_marks(path):
    """The pupil marks of labels_manual.json: read_manual(path)[0]."""
    return read_manual(path)[0]


def _point(p):
    """[x, y] -> (x, y) floats, None unless both are finite numbers."""
    try:
        x, y = float(p[0]), float(p[1])
    except (TypeError, ValueError, IndexError, KeyError):
        return None
    return (x, y) if math.isfinite(x) and math.isfinite(y) else None


def _points(ps, least=2):
    """[[x, y], ...] -> [(x, y), ...] (unreadable points left out), None with fewer than `least`."""
    if not isinstance(ps, list):
        return None
    out = [q for q in (_point(p) for p in ps) if q is not None]
    return out if len(out) >= least else None


def split_outline(pts):
    """A closed eye outline (along one lid and back along the other, camera px) -> (upper, lower) polylines: the two
    chains between its leftmost and rightmost points, the upper one the chain higher in the picture (smaller y)."""
    if pts and len(pts) > 3 and pts[0] == pts[-1]:
        pts = pts[:-1]
    if not pts or len(pts) < 4:
        return None, None
    n = len(pts)
    a = min(range(n), key=lambda i: pts[i][0])
    b = max(range(n), key=lambda i: pts[i][0])
    if a == b:
        return None, None
    one = [pts[(a + k) % n] for k in range((b - a) % n + 1)]
    two = [pts[(b + k) % n] for k in range((a - b) % n + 1)]
    if len(one) < 2 or len(two) < 2:
        return None, None
    return (one, two) if np.mean([p[1] for p in one]) < np.mean([p[1] for p in two]) else (two, one)


def read_manual(path):
    """labels_manual.json (version 1) -> (marks, shapes), both keyed by (frame_id, eye); coordinates in pixels of the
    unmirrored camera frame (0 = the left or top edge, a pixel's centre at +0.5).
      marks {key: {"state", "pupil", "iris_r"}}: "pupil" (x, y), None unless the state is "visible"; a "visible" entry
        without a readable pupil (only shapes marked so far) is no pupil mark.
      shapes {key: {"state", "iris": (cx, cy, r) | None, "upper": [(x, y), ...] | None, "lower": ...}}: the iris ellipse's
        centre and mean radius ((rx + ry) / 2), the eye outline split into its lids (split_outline). Only entries with a
        shape, or "closed" (no iris to see).
    A missing or unreadable file, or another version, has none; a later entry for the same frame replaces an earlier.
    iris_points, eye_outline_open (half drawn), lid_top / lid_bottom and every other key are ignored."""
    try:
        doc = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}, {}
    if not isinstance(doc, dict) or doc.get("version") != 1 or not isinstance(doc.get("frames"), list):
        return {}, {}
    marks, shapes = {}, {}
    for f in doc["frames"]:
        try:
            key, state = (int(f["frame_id"]), str(f["eye"])), f["state"]
        except (KeyError, TypeError, ValueError):
            continue
        if key[1] not in EYES or state not in ("visible", "closed", "not_visible"):
            continue
        marks.pop(key, None)
        shapes.pop(key, None)
        iris = None
        ell = f.get("iris")
        if state == "visible" and isinstance(ell, dict):
            c, rx, ry = _point((ell.get("cx"), ell.get("cy"))), ell.get("rx"), ell.get("ry")
            if c and all(isinstance(r, (int, float)) and math.isfinite(r) and r > 0 for r in (rx, ry)):
                iris = (c[0], c[1], (float(rx) + float(ry)) / 2.0)
        upper, lower = split_outline(_points(f.get("eye_outline"), 4)) if state != "closed" else (None, None)
        if iris or upper or state == "closed":
            shapes[key] = {"state": state, "iris": iris, "upper": upper, "lower": lower}
        pupil = None
        if state == "visible":
            pupil = _point(f.get("pupil")) if isinstance(f.get("pupil"), list) else None
            if pupil is None:
                continue
        r = f.get("iris_r")
        r = float(r) if isinstance(r, (int, float)) and math.isfinite(r) and r > 0 else None
        marks[key] = {"state": state, "pupil": pupil, "iris_r": r}
    return marks, shapes


def read_auto(path):
    """labels_auto.json (version AUTO_VERSION, the app's classical finders) -> (frame (w, h) or None, {(frame_id, eye):
    {"pupil": (x, y) | None, "iris": (cx, cy, r) | None, "upper": [(x, y), ...] | None, "lower": ...}}): only the finds at
    AUTO_CONF or more; frames with none left out. Camera pixels of the unmirrored frame, as labels_manual.json. A missing
    or unreadable file, or another version, has none."""
    try:
        doc = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None, {}
    if not isinstance(doc, dict) or doc.get("version") != AUTO_VERSION or not isinstance(doc.get("frames"), list):
        return None, {}
    fr = doc.get("frame")
    frame = (int(fr[0]), int(fr[1])) if isinstance(fr, list) and len(fr) == 2 and all(
        isinstance(v, (int, float)) and v > 0 for v in fr) else None

    def conf(f, k):
        c = f.get(k)
        return isinstance(c, (int, float)) and math.isfinite(c) and c >= AUTO_CONF
    out = {}
    for f in doc["frames"]:
        try:
            key = (int(f["frame_id"]), str(f["eye"]))
        except (KeyError, TypeError, ValueError):
            continue
        if key[1] not in EYES:
            continue
        pupil = _point(f.get("pupil")) if conf(f, "pupil_conf") and isinstance(f.get("pupil"), list) else None
        iris = None
        if conf(f, "iris_conf") and isinstance(f.get("iris"), list) and len(f["iris"]) == 3:
            c, r = _point(f["iris"][:2]), f["iris"][2]
            if c and isinstance(r, (int, float)) and math.isfinite(r) and r > 0:
                iris = (c[0], c[1], float(r))
        upper = lower = None
        if conf(f, "lid_conf"):
            upper, lower = _points(f.get("lid_upper")), _points(f.get("lid_lower"))
        if pupil or iris or upper or lower:
            out[key] = {"pupil": pupil, "iris": iris, "upper": upper, "lower": lower}
    return frame, out


def to_input_space(pts, rect, eye):
    """Camera points [(x, y), ...] -> (u, v) arrays in the network input: the crop rectangle (x, y, w, h) (crop_rect:
    moved by the slip offset), scaled to 0..1, the right eye's u mirrored."""
    a = np.asarray(pts, np.float64).reshape(-1, 2)
    u, v = (a[:, 0] - rect[0]) / rect[2], (a[:, 1] - rect[1]) / rect[3]
    return (1.0 - u if eye == "right" else u), v


def lid_samples(pts, rect, eye):
    """A lid polyline (camera px) -> v at each LID_FINE_U in the network input (float32 [13]): mapped, sorted by u,
    linearly interpolated; NaN outside the polyline's u range or out of LID_V_RANGE."""
    out = np.full(len(LID_FINE_U), np.nan, np.float32)
    u, v = to_input_space(pts, rect, eye)
    o = np.argsort(u, kind="stable")
    u, v = u[o], v[o]
    keep = np.concatenate([[True], np.diff(u) > 1e-9])
    u, v = u[keep], v[keep]
    if len(u) < 2:
        return out
    fu = np.asarray(LID_FINE_U)
    val = np.interp(fu, u, v)
    ok = (fu >= u[0]) & (fu <= u[-1]) & (val >= LID_V_RANGE[0]) & (val <= LID_V_RANGE[1])
    out[ok] = val[ok]
    return out


def _match(ref, at, img, pred, half, search):
    """Where the patch of `ref` around `at` (camera px) sits in `img`, searched within `search` px of `pred`: (x, y, score),
    score the normalised correlation (1 = the same patch). Images are float32, lightly blurred."""
    pad = half + search + 2
    h, w = img.shape
    rp = cv2.copyMakeBorder(ref, pad, pad, pad, pad, cv2.BORDER_REPLICATE)
    ip = cv2.copyMakeBorder(img, pad, pad, pad, pad, cv2.BORDER_REPLICATE)
    ix, iy = min(max(int(math.floor(at[0])), 0), w - 1), min(max(int(math.floor(at[1])), 0), h - 1)
    fx, fy = at[0] - ix, at[1] - iy
    jx = min(max(int(math.floor(pred[0] - fx + 0.5)), 0), w - 1)
    jy = min(max(int(math.floor(pred[1] - fy + 0.5)), 0), h - 1)
    tmpl = rp[iy + pad - half:iy + pad + half + 1, ix + pad - half:ix + pad + half + 1]
    if float(tmpl.std()) < 2.0:
        return pred[0], pred[1], 0.0
    region = ip[jy + pad - half - search:jy + pad + half + search + 1, jx + pad - half - search:jx + pad + half + search + 1]
    res = cv2.matchTemplate(region, tmpl, cv2.TM_CCOEFF_NORMED)
    py, px = np.unravel_index(int(np.argmax(res)), res.shape)
    score = float(res[py, px])

    def sub(a, c, b):
        d = a - 2 * c + b
        return 0.5 * (a - b) / d if d < 0 else 0.0
    dx = sub(res[py, px - 1], res[py, px], res[py, px + 1]) if 0 < px < res.shape[1] - 1 else 0.0
    dy = sub(res[py - 1, px], res[py, px], res[py + 1, px]) if 0 < py < res.shape[0] - 1 else 0.0
    return jx - search + px + dx + fx, jy - search + py + dy + fy, score


class Session:
    """One recording folder: its rows and labels (images are decoded on demand)."""

    def __init__(self, folder, ipd_mm=64.0, marks=None, auto=True):
        """marks: the marks file to use (None: the session's own labels_manual.json); auto: read labels_auto.json."""
        self.folder = Path(folder)
        self.meta = {}
        try:
            self.meta = json.loads((self.folder / "meta.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            pass
        geo = self.meta.get("geometry") or {}
        self.dist_m = float(geo.get("distance_m") or 1.0)
        self.ipd_m = float(self.meta.get("ipd_mm") or ipd_mm) / 1000.0
        self.ignored = read_ignored(self.folder / IGNORED_FILE)
        # an incomplete recording is never trained on, and may still be being written: its labels.csv is not opened at all
        # (on Windows an open file cannot be replaced, which the recorder does when it ends)
        self.rows = self._read_rows() if self.complete else []
        self.marks, self.shapes = read_manual(marks if marks is not None else self.folder / MANUAL_FILE)
        self.auto_frame, self.auto = read_auto(self.folder / AUTO_FILE) if auto else (None, {})
        self.pupil_stats = {}
        self.shape_stats = {}       # labelled frames by kind (Session.load)
        self.slip_offset = {}       # {eye: (dx, dy)} camera px: where this recording's face sits (slip.align_sessions)

    @property
    def name(self):
        return self.folder.name

    @property
    def own(self):
        return (self.meta.get("config") or {}).get("recorded_by") == "DreamAirEye"

    @property
    def labelled(self):
        """Recorded with the app's labelled protocol: the steps' labels are used as they are, no label rules on top."""
        try:
            return int((self.meta.get("config") or {}).get("label_version") or 0) >= LABEL_VERSION
        except (TypeError, ValueError):
            return False

    @property
    def complete(self):
        """Reached its end: meta.json (written when a recording ends) says when, and not that it was stopped. A recording or
        calibration section that didn't reach its done screen is never trained on (The app's EyeRecordings.Complete, the same rule)."""
        return bool(self.meta.get("ended")) and not self.meta.get("aborted")

    @property
    def full(self):
        """A complete recording (not a top-up): can be held out to test a model."""
        m = self.meta
        return bool(m.get("ended")) and not m.get("aborted") and not m.get("topup") and m.get("note") != "top-up" \
            and sum(1 for r in self.rows if r["settle"] != "1") > FULL_MIN_ROWS

    def _read_rows(self):
        p = self.folder / "labels.csv"
        if not p.exists():
            return []
        sizes = {e: (self.folder / f"{e}.bin").stat().st_size if (self.folder / f"{e}.bin").exists() else 0 for e in EYES}
        rows = []
        with open(p, encoding="utf-8", newline="") as f:
            for row in csv.DictReader(f):
                if row.get("kind") == "message" or row.get("eye") not in EYES:
                    continue
                if (row.get("step_index") or "0") in self.ignored:
                    continue
                try:
                    off, ln = int(row["byte_offset"]), int(row["byte_len"])
                except (KeyError, ValueError):
                    continue
                if off + ln > sizes[row["eye"]]:
                    break                                  # still being written
                rows.append(row)
        start = {}
        for r in rows:
            t = _num(r.get("t_session"))
            s = r.get("step_index") or "0"
            if not math.isnan(t):
                start[s] = min(start.get(s, t), t)
        moved = {}      # (step, eye) -> (target, when it last changed): how long a jumping dot (saccade) has held still
        for r in rows:
            t = _num(r.get("t_session"))
            r["_t"] = t
            r["_t_in_step"] = t - start.get(r.get("step_index") or "0", t) if not math.isnan(t) else NAN
            k, tgt = (r.get("step_index") or "0", r["eye"]), (r.get("target_yaw_deg"), r.get("target_pitch_deg"))
            last = moved.get(k)
            if last is None or last[0] != tgt:
                moved[k] = last = (tgt, t)
            r["_t_on_target"] = t - last[1] if not (math.isnan(t) or math.isnan(last[1])) else NAN
        return rows

    def distance(self, row):
        """How far the row's dot is (m): its target_dist_m (recordings since the near grid), else the session's distance."""
        d = _num(row.get("target_dist_m"))
        return d if d > 0 else self.dist_m

    def label(self, row, opts):
        """Label vector for one row, or None when the row is not used."""
        eye = row["eye"]
        side = "l" if eye == "left" else "r"
        phase = row.get("phase", "")
        pid = PHASE_ID.get(phase, 0)
        openness = _num(row.get(f"openness_{side}"))
        old = not self.labelled
        if row.get("settle") == "1":
            # the start of a wink (older sessions only): only the eye that stays open, once the prompt has been heard
            if not (old and opts.get("wink_onset", True) and phase in ("wink_left", "wink_right") and openness > 0.5
                    and row["_t_in_step"] >= WINK_ONSET_S):
                return None
        if phase == NO_EYE_PHASE:
            return self._no_eye_label(row)
        if phase in SACCADE_PHASES and not row["_t_on_target"] >= SACCADE_SETTLE_S:
            return None                 # the eye is still on its way to the dot that just jumped
        yaw, pitch = _num(row.get("target_yaw_deg")), _num(row.get("target_pitch_deg"))
        valid = _num(row.get(f"gaze_valid_{side}", "1"))
        if math.isnan(valid):
            valid = 1.0 if (math.isnan(openness) or openness >= 0.6) else 0.0
        squint = _num(row.get("squint"))
        so = opts.get("squint_open", SQUINT_OPEN)
        if old and so is not None:
            if phase == "squint" and math.isnan(openness):
                openness = 1.0 - (1.0 - so) * (1.0 if math.isnan(squint) else squint)
            elif phase == "slow_squint" and math.isnan(openness) and not math.isnan(squint):
                openness = 1.0 - (1.0 - so) * squint
        if valid < 0.5 and phase in SQUINT_GAZE_PHASES and opts.get("squint_target_gaze", True):
            valid = 1.0     # the recording says "no gaze" for a squint, but the eyes were on the dot: its place is the label
        gaze_ok = valid >= 0.5 and not math.isnan(yaw) and not math.isnan(pitch)
        if gaze_ok and not opts.get("squint_gaze", True) and phase in ("squint", "slow_squint", "closed_tight"):
            gaze_ok = False
        if gaze_ok:
            yaw, pitch = eye_direction(yaw, pitch, eye, self.ipd_m, self.distance(row))
            if eye == "right":
                yaw = -yaw
            # a dot further out than the eyes turn: the head moved (world-fixed dots), the eye isn't on it
            gaze_ok = abs(yaw) <= MAX_GAZE_DEG and abs(pitch) <= MAX_GAZE_DEG
        if not gaze_ok:
            yaw = pitch = NAN
        settle = row.get("settle") == "1"
        shut = 0.0 if (not settle and openness <= SHUT_OPEN) else NAN
        y = [yaw, pitch, openness, squint, _num(row.get("wide")), 0.0 if eye == "left" else 1.0,
             1.0 if gaze_ok else 0.0, float(pid), _num(row.get("brow_up")), _num(row.get("brow_down")),
             1.0 if settle else 0.0, NAN, NAN, shut] + [NAN] * (NCOL - 14)
        y[PUP_W] = y[IRIS_W] = y[LID_W] = 1.0
        y[IRIS_VIS] = shut
        y[LID_SHUT] = 1.0 if shut == 0.0 else NAN
        return y

    def _no_eye_label(self, row):
        """A frame with no eye in it: no gaze, openness or expression label; no pupil and no iris (a finder's find on the
        gasket is wrong, so the labels_auto.json one is not used either, see load)."""
        y = [NAN] * NCOL
        y[EYE] = 0.0 if row["eye"] == "left" else 1.0
        y[GAZE_OK] = 0.0
        y[PHASE] = float(PHASE_ID[NO_EYE_PHASE])
        y[ONSET] = 0.0
        y[PUP_VIS] = y[IRIS_VIS] = 0.0
        y[PUP_W] = y[IRIS_W] = 1.0
        return y

    def _bare_label(self, row):
        """A marked frame the other labels leave out (in a prompt's settle time): its pupil and shape labels only."""
        y = [NAN] * NCOL
        y[PUP_W] = y[IRIS_W] = y[LID_W] = 1.0
        y[EYE] = 0.0 if row["eye"] == "left" else 1.0
        y[GAZE_OK] = 0.0
        y[PHASE] = float(PHASE_ID.get(row.get("phase", ""), 0))
        y[ONSET] = 1.0 if row.get("settle") == "1" else 0.0
        return y

    def blink_targets(self, crop):
        """Openness labels for natural blinking, from the images: {(frame_id, eye): openness}.

        Per blink prompt and eye, each frame's crop (BLINK_SIZE) is compared with the prompt's median frame, which is the
        open eye (blinks are a small part of a prompt): d = mean absolute difference. A blink is a run of frames over
        median(d) + 4 MAD + 3, at most BLINK_MAX_S long. Its frames get openness 1 - (d - base) / (peak - base), clipped
        to 0..1, where base = median(d) and peak = the prompt's median blink peak (a full blink); so a partial blink is
        labelled partly open. Frames under the threshold and more than BLINK_EDGE frames from a blink are labelled open (1).
        A prompt whose typical blink changes the image less than BLINK_MIN_RISE over base is left unlabelled.
        """
        groups = {}
        for r in self.rows:
            if r.get("phase") in BLINK_PHASES and r.get("settle") != "1" and for_stats(r) and _key(r) is not None:
                groups.setdefault((r.get("step_index") or "0", r["eye"]), []).append(r)
        out = {}
        for (_, eye), rows in groups.items():
            rows.sort(key=lambda r: r["_t"])
            frames = self.decode(rows)
            ok = [(r, f) for r, f in zip(rows, frames) if f is not None]
            if len(ok) < 30:
                continue
            rows = [r for r, _ in ok]
            ims = np.stack([prep_eye(f, eye, BLINK_SIZE, crop.get(eye) if crop else None, mirror=False,
                                     offset=self.slip_offset.get(eye))
                            for _, f in ok]).astype(np.float32)
            d = np.abs(ims - np.median(ims, 0)).mean((1, 2))
            base = float(np.median(d))
            thr = base + 4.0 * float(np.median(np.abs(d - base))) + 3.0
            t = np.array([r["_t"] for r in rows])
            events, i = [], 0
            while i < len(d):
                if d[i] <= thr:
                    i += 1
                    continue
                j = i
                while j < len(d) and d[j] > thr:
                    j += 1
                events.append((i, j))
                i = j
            blinks = [(i, j) for i, j in events if t[j - 1] - t[i] <= BLINK_MAX_S]
            if not blinks:
                continue
            peak = float(np.median([d[i:j].max() for i, j in blinks]))
            if peak - base < BLINK_MIN_RISE:
                continue
            near = np.zeros(len(d), bool)
            for i, j in events:
                near[max(0, i - BLINK_EDGE):j + BLINK_EDGE] = True
            for k, r in enumerate(rows):
                if not near[k]:
                    out[_key(r)] = 1.0
            for i, j in blinks:
                for k in range(i, j):
                    out[_key(rows[k])] = float(min(max(1.0 - (d[k] - base) / (peak - base), 0.0), 1.0))
        return out

    def pupil_targets(self):
        """Pupil labels from the marks: {(frame_id, eye): (x, y, visible)}, x and y in pixels of the unmirrored camera frame
        (NaN when not visible). Sets pupil_stats (marks used, frames labelled, frames dropped).
          - Every mark labels its own frame.
          - A visible mark on a fixation prompt (PUPIL_FIXATION) labels the prompt's other frames of that eye, after the
            settle time and up to PROPAGATE_S from it.
          - Pursuit (PUPIL_PURSUIT): the frames between two visible marks at most PURSUIT_GAP_S apart get the position
            interpolated in time.
          - Each such frame's pupil is found again by matching the marked frame's eye patch near that position; the frame is
            dropped when the patch moved more than MOVE_PX (a saccade) or no longer matches (MATCH_MIN: a blink, the lid).
          - closed and not_visible marks label only their frame; a prompt that says the eye is shut is already labelled
            not visible (label()).
        """
        groups, rows_of = {}, {}
        for r in self.rows:
            k = _key(r)
            if k is None:
                continue
            g = (r.get("step_index") or "0", r["eye"])
            rows_of.setdefault(g, []).append(r)
            if k in self.marks:
                groups.setdefault(g, []).append(r)
        out, dropped = {}, 0
        for g, marked in groups.items():
            for r in marked:
                m = self.marks[_key(r)]
                out[_key(r)] = (m["pupil"][0], m["pupil"][1], 1.0) if m["state"] == "visible" else (NAN, NAN, 0.0)
            seen = [(r["_t"], r, self.marks[_key(r)]) for r in marked if self.marks[_key(r)]["state"] == "visible"
                    and not math.isnan(r["_t"])]
            phase = marked[0].get("phase", "")
            if not seen or phase not in PUPIL_FIXATION + PUPIL_PURSUIT:
                continue
            seen.sort(key=lambda s: s[0])
            cands = [r for r in rows_of[g] if r.get("settle") != "1" and _key(r) not in self.marks and not math.isnan(r["_t"])]
            plan = []           # (row, predicted position, the mark whose patch is matched)
            for r in cands:
                t = r["_t"]
                if phase in PUPIL_FIXATION:
                    near = min(seen, key=lambda s: abs(s[0] - t))
                    if abs(near[0] - t) <= PROPAGATE_S:
                        plan.append((r, near[2]["pupil"], near))
                else:
                    for a, b in zip(seen, seen[1:]):
                        if a[0] < t < b[0] and b[0] - a[0] <= PURSUIT_GAP_S:
                            f = (t - a[0]) / (b[0] - a[0])
                            pa, pb = a[2]["pupil"], b[2]["pupil"]
                            plan.append((r, (pa[0] + f * (pb[0] - pa[0]), pa[1] + f * (pb[1] - pa[1])),
                                         a if f < 0.5 else b))
                            break
            if not plan:
                continue
            refs = {id(s[1]): s for _, _, s in plan}
            ref_rows = [s[1] for s in refs.values()]
            frames = self.decode(ref_rows + [p[0] for p in plan])
            blur = [None if f is None else cv2.GaussianBlur(f.astype(np.float32), (0, 0), 1.0) for f in frames]
            ref_img = {id(r): b for r, b in zip(ref_rows, blur)}
            for (r, pred, s), img in zip(plan, blur[len(ref_rows):]):
                ref = ref_img[id(s[1])]
                if img is None or ref is None or img.shape != ref.shape:
                    dropped += 1
                    continue
                iris = s[2]["iris_r"]
                half = int(round(min(max(1.2 * iris, 8), 30))) if iris else max(8, int(round(0.07 * min(img.shape))))
                x, y, score = _match(ref, s[2]["pupil"], img, pred, half, int(math.ceil(MOVE_PX)) + 3)
                if score >= MATCH_MIN and math.hypot(x - pred[0], y - pred[1]) <= MOVE_PX:
                    out[_key(r)] = (x, y, 1.0)
                else:
                    dropped += 1
        self.pupil_stats = {"marks": sum(len(v) for v in groups.values()), "frames": len(out),
                            "visible": sum(1 for v in out.values() if v[2] > 0.5), "dropped": dropped}
        return out

    def decode(self, rows):
        """Grey camera frames of rows (None where a JPEG does not decode)."""
        files = {e: open(self.folder / f"{e}.bin", "rb") for e in EYES}
        try:
            out = []
            for r in rows:
                f = files[r["eye"]]
                f.seek(int(r["byte_offset"]))
                out.append(cv2.imdecode(np.frombuffer(f.read(int(r["byte_len"])), np.uint8), cv2.IMREAD_GRAYSCALE))
            return out
        finally:
            for f in files.values():
                f.close()

    def load(self, size, crop, opts=None):
        """(images uint8 [N, size, size], labels float32 [N, NCOL], step index int64 [N]). Pupil, iris and lid labels
        (marks, shapes, labels_auto.json) are mapped into the network input like the image: the crop moved by the
        recording's slip offset (crop_rect), scaled to 0..1, the right eye mirrored. A hand mark wins over a finder; a step
        that says the eye is shut wins over a finder's pupil or iris. Sets shape_stats."""
        opts = opts or {}
        pupils = self.pupil_targets() if self.marks else {}
        blinks = self.blink_targets(crop) if opts.get("blink_labels", True) else {}
        keep, labels = [], []
        for r in self.rows:
            y = self.label(r, opts)
            if y is None and (_key(r) in pupils or _key(r) in self.shapes):
                y = self._bare_label(r)
            b = blinks.get(_key(r))
            if y is not None and b is not None:
                y[OPEN] = b
                if b < BLINK_GAZE_OPEN:
                    y[YAW] = y[PITCH] = NAN
                    y[GAZE_OK] = 0.0
                if b <= SHUT_OPEN:
                    y[PUP_VIS] = y[IRIS_VIS] = 0.0
                    y[LID_SHUT] = 1.0
            if y is not None:
                keep.append(r)
                labels.append(y)
        auto_w = float(opts.get("auto_w", AUTO_W))
        stats = dict.fromkeys(("pupil_auto", "iris_manual", "iris_auto", "lid_manual", "lid_auto"), 0)
        ims, ys, groups = [], [], []
        for r, y, g in zip(keep, labels, self.decode(keep)):
            if g is None:
                continue
            eye, key = r["eye"], _key(r)
            off = self.slip_offset.get(eye) or (0, 0)
            ims.append(prep_eye(g, eye, size, crop.get(eye) if crop else None, offset=off))
            rect = crop_rect(crop[eye], g.shape[1], g.shape[0], off) if crop else (0, 0, g.shape[1], g.shape[0])
            p = pupils.get(key)
            if p is not None:
                y[PUP_X] = y[PUP_Y] = NAN
                y[PUP_VIS] = p[2]
                if p[2] > 0.5:
                    u, v = to_input_space([p[:2]], rect, eye)
                    if 0.0 <= u[0] <= 1.0 and 0.0 <= v[0] <= 1.0:
                        y[PUP_X], y[PUP_Y] = u[0], v[0]
                    else:
                        y[PUP_VIS] = NAN          # outside the eye crop: the network can't see it
            man = self.shapes.get(key)
            auto = self.auto.get(key)
            if auto and self.auto_frame and self.auto_frame != (g.shape[1], g.shape[0]):
                auto = None                       # labelled on frames of another size
            if man and man["state"] == "closed":
                y[IRIS_VIS], y[IRIS_W], y[LID_SHUT] = 0.0, 1.0, 1.0
            if p is None and auto and auto["pupil"] and math.isnan(y[PUP_VIS]):
                u, v = to_input_space([auto["pupil"]], rect, eye)
                if 0.0 <= u[0] <= 1.0 and 0.0 <= v[0] <= 1.0:
                    y[PUP_X], y[PUP_Y], y[PUP_VIS], y[PUP_W] = u[0], v[0], 1.0, auto_w
                    stats["pupil_auto"] += 1
            for src, w, kind in ((man, 1.0, "manual"), (auto, auto_w, "auto")):
                if src and src["iris"] and (kind == "manual" or math.isnan(y[IRIS_VIS])):
                    u, v = to_input_space([src["iris"][:2]], rect, eye)
                    if 0.0 <= u[0] <= 1.0 and 0.0 <= v[0] <= 1.0:
                        y[IRIS_X], y[IRIS_Y], y[IRIS_R] = u[0], v[0], src["iris"][2] / rect[2]
                        y[IRIS_VIS], y[IRIS_W] = 1.0, w
                        stats["iris_" + kind] += 1
                    elif kind == "manual":
                        y[IRIS_VIS] = NAN         # outside the eye crop
                    break
            no_eye = r.get("phase") == NO_EYE_PHASE
            for src, w, kind in ((man, 1.0, "manual"), (auto, auto_w, "auto")):
                if not no_eye and src and (src["upper"] or src["lower"]):
                    up = lid_samples(src["upper"], rect, eye) if src["upper"] else np.full(len(LID_FINE_U), np.nan)
                    lo = lid_samples(src["lower"], rect, eye) if src["lower"] else np.full(len(LID_FINE_U), np.nan)
                    if np.isfinite(up).any() or np.isfinite(lo).any():
                        y[LID_UP:LID_LO], y[LID_LO:LID_SHUT], y[LID_W] = list(up), list(lo), w
                        stats["lid_" + kind] += 1
                        break
            ys.append(y)
            groups.append(int(r.get("step_index") or 0))
        self.shape_stats = stats
        if not ims:
            return np.zeros((0, size, size), np.uint8), np.zeros((0, NCOL), np.float32), np.zeros((0,), np.int64)
        return np.stack(ims), np.asarray(ys, np.float32), np.asarray(groups, np.int64)


def find_sessions(*dirs):
    out = []
    for d in dirs:
        d = Path(d)
        if d.is_dir():
            out += sorted(p for p in d.iterdir() if p.is_dir() and (p / "labels.csv").exists())
    return out


# ----------------------------------------------------------------------------------------------- automatic crop
def auto_crop(sessions, every=3, cover=0.9, min_frac=0.6, max_frac=0.8):
    """Per eye, the square where the image follows the gaze: per pixel, how much of its brightness a quadratic in the
    dot's direction explains (R^2) over the fixation prompts; the smallest square holding `cover` of that (above the
    median), clamped to min_frac..max_frac of the frame. Falls back to DEFAULT_CROP without enough fixations. Frames are
    lined up first (moved back by each recording's slip offset), so the square fits the lined-up recordings."""
    crop = {}
    for eye in EYES:
        r2s, shape = [], None
        for s in sessions:
            rows = [r for r in s.rows if r["eye"] == eye and r.get("settle") != "1" and for_stats(r)
                    and PHASE_ID.get(r.get("phase", ""), 0) in FIXATION]
            rows = rows[::every]
            labs = [s.label(r, {}) for r in rows]
            pick = [(r, y) for r, y in zip(rows, labs) if y is not None and y[GAZE_OK] > 0.5]
            if len(pick) < 200:
                continue
            frames = s.decode([r for r, _ in pick])
            off = s.slip_offset.get(eye)
            if off:
                frames = [None if f is None else slip.shift(f, -off[0], -off[1]) for f in frames]
            ok = [(f, y) for f, y in zip(frames, (y for _, y in pick)) if f is not None]
            if shape is None:
                shape = ok[0][0].shape
            ok = [(f, y) for f, y in ok if f.shape == shape]
            X = np.stack([cv2.resize(f, (100, 100), interpolation=cv2.INTER_AREA) for f, _ in ok]).reshape(len(ok), -1)
            X = X.astype(np.float32)
            yy = np.array([y[YAW] for _, y in ok], np.float32) / 20
            pp = np.array([y[PITCH] for _, y in ok], np.float32) / 20
            if eye == "right":
                yy = -yy                       # labels are mirrored; the frame here is not
            A = np.stack([np.ones_like(yy), yy, pp, yy * yy, pp * pp, yy * pp], 1)
            coef, *_ = np.linalg.lstsq(A, X, rcond=None)
            res = X - A @ coef
            r2s.append((1 - res.var(0) / np.maximum(X.var(0), 1e-3)).reshape(100, 100))
        if not r2s:
            crop[eye] = DEFAULT_CROP[eye]
            continue
        h, w = shape
        r2 = cv2.resize(cv2.GaussianBlur(np.mean(r2s, 0).astype(np.float32), (0, 0), 2), (w, h))
        wgt = np.clip(r2 - np.median(r2), 0, None)
        wgt /= max(float(wgt.sum()), 1e-9)
        n = min(w, h)
        best = None
        for side in range(int(n * min_frac), int(n * max_frac) + 1, 2):
            for y0 in range(0, h - side + 1, 2):
                c = np.concatenate([[0.0], np.cumsum(wgt[y0:y0 + side].sum(0))])
                mass = c[side:] - c[:-side]
                x0 = int(np.argmax(mass))
                if mass[x0] >= cover:
                    best = (x0, y0, side)
                    break
            if best:
                break
        if best is None:
            side = int(n * max_frac)
            ys, xs = np.mgrid[0:h, 0:w]
            cx, cy = float((wgt * xs).sum()), float((wgt * ys).sum())
            best = (int(min(max(cx - side / 2, 0), w - side)), int(min(max(cy - side / 2, 0), h - side)), side)
        x0, y0, side = best
        crop[eye] = (x0 / w, y0 / h, (x0 + side) / w, (y0 + side) / h)
    return crop
