# The app eye tracking: trains the app's own eye model (model format "dae-eye" v3) from the user's recordings.
# Based on ideas from Dream Air Eye Tracking by Venti FBT LLC (eyetrack/train.py: the network, augmentation, losses and
# progress output), used with the author's permission; this is the app's own implementation.
"""Trains the eye model and exports it for live tracking.

    python -u -m dae_eye.train --data <type folder>\\sessions --out <type folder> --ipd <mm>
           [--extra-data <folder>]... [--epochs N] [--size 112] [--crop auto|default|full] [--crop-rect "x0,y0,x1,y1;x0,y0,x1,y1"]
           [--seed 0] [--cpu] [--fresh] [--gentle]

Before training, a short screening run on every recording finds the prompts where the eye wasn't on the dot (not ready
yet, looking away): a prompt the screening model can't fit, far off where it fits the others, loses its gaze labels for
both passes and for every score (--screen off turns this off). Then two passes:
  1. held out: one complete recording (the newest the app one, when there are two or more; otherwise every 5th prompt,
     whole prompts) is kept for testing. Rounds go on until the held-out error stops improving.
  2. final: the same training on every recording for the best number of rounds. Its scores in model_meta.json are
     the held-out ones of pass 1.
Before replacing a model, the current one is scored on the same held-out recording (when it has not trained on it); a
better current model is kept (exit code 4). See the model contract for the outputs, the meta and the exit codes.

Optional heads, each trained only when the training data holds enough of its labels: pupil (v3.1, --pupil), iris and lid
curves (v3.2, --iris, --lids), from the user's marks (labels_manual.json) and the app's eye finders (labels_auto.json,
--auto-labels off ignores it). Without those labels the model is exactly what it was before.
"""
import argparse
import copy
import math
import sys
import time
from pathlib import Path

import numpy as np

EXIT_OK, EXIT_NO_DATA, EXIT_ERROR, EXIT_STOPPED, EXIT_KEPT = 0, 1, 2, 3, 4
GAZE_PHASES = ("grid", "grid_edge", "grid_inner", "grid_check", "pursuit", "look_down_open", "look_up_open", "slip_push",
               "grid_bright", "grid_near", "saccade")
# openness by kind of prompt, for the held-out comparison of the openness output with openness from the lid curves
OPEN_GROUPS = {"blinks": ("blink_natural", "slow_blink", "closed", "closed_tight", "wink_left", "wink_right",
                          "wink_left_tilt", "wink_right_tilt"),
               "half_closed": ("lid_75", "half_closed", "lid_25"),
               "squint": ("squint", "slow_squint"),
               "smile": ("smile", "laugh", "smile_wink_left", "smile_wink_right")}
SMILE_PHASES = OPEN_GROUPS["smile"]
DEFAULTS = dict(size=112, width=32, depth=1, batch=256, lr=2e-3, wd=1e-4, aug=1.0, glints=0.0, ema=0.0, epochs=40,
                patience=8, min_frac=0.6, squint_open=0.6, wink_onset=True, squint_gaze=True,
                pupil=False, pupil_w=1.0, pupil_vis=0.3, couple=0.0,
                iris=False, iris_w=1.0, iris_vis=0.3, lid=False, lid_w=1.0, present=False, present_w=1.0)
PUPIL_MIN = 100        # visible pupil labels needed in the training data before the pupil head is trained
IRIS_MIN = 100         # ... visible iris labels before the iris head is trained
LID_MIN = 100          # ... frames with a lid curve before the lid head is trained
PRESENT_MIN = 100      # ... frames with no eye in them (phase no_eye) before the present head is trained
PRESENT_NEG_W = 5.0    # a no-eye frame counts this much against an eye frame in the present loss (there are far fewer)
SCREEN_ROUNDS = 6      # the screening run's rounds (at most --epochs)
SCREEN_MIN_DEG = 5.0   # a prompt (one eye) is left out when the screening model is off by more than this on average ...
SCREEN_FACTOR = 5.0    # ... and more than this times the median prompt's error
GATE_LOGVAR = -2.5     # the live engine drops an eye whose gaze_logvar (mean of both axes) is above this (gate_logvar_abs)
LV_HIDDEN = -1.0       # with the coupling loss, a frame whose pupil is labelled not visible is pushed to at least this


# ----------------------------------------------------------------------------------------------- augmentation (GPU)
def augment(torch, F, x, s=1.0, glints=0.0):
    """x: float [N,1,H,W] in 0..1. Headset slip (shift, turn, scale), exposure (gamma, contrast, brightness, uneven
    light), focus blur, lashes / shadows (dark bands), sensor noise and, optionally, extra IR glints. Returns the images and
    the affine [N,2,3] of the slip (see move_pupils)."""
    n, _, h, w = x.shape
    dev = x.device

    def r(*shape):
        return torch.rand(*shape, device=dev)
    ang = (r(n) - 0.5) * 2 * math.radians(7) * s
    sc = 1 + (r(n) - 0.5) * 0.16 * s
    tx, ty = (r(n) - 0.5) * 0.18 * s, (r(n) - 0.5) * 0.18 * s    # +-0.09 grid units: the follower lags a slip, ~1-3 px off
    cos, sin = torch.cos(ang) / sc, torch.sin(ang) / sc
    theta = torch.stack([torch.stack([cos, -sin, tx], 1), torch.stack([sin, cos, ty], 1)], 1)
    x = F.grid_sample(x, F.affine_grid(theta, x.shape, align_corners=False), mode="bilinear", padding_mode="border",
                      align_corners=False)
    x = x.clamp(1e-4, 1) ** torch.exp((r(n, 1, 1, 1) - 0.5) * 0.7 * s)
    x = x * (1 + (r(n, 1, 1, 1) - 0.5) * 0.5 * s) + (r(n, 1, 1, 1) - 0.5) * 0.2 * s
    gx = torch.linspace(-1, 1, w, device=dev).view(1, 1, 1, w)
    gy = torch.linspace(-1, 1, h, device=dev).view(1, 1, h, 1)
    a = (r(n, 2, 1, 1) - 0.5) * 0.25 * s
    x = x * (1 + a[:, :1] * gx + a[:, 1:] * gy)
    k = torch.tensor([1.0, 4.0, 6.0, 4.0, 1.0], device=dev) / 16
    xb = F.conv2d(F.pad(x, (2, 2, 0, 0), mode="replicate"), k.view(1, 1, 1, 5))
    xb = F.conv2d(F.pad(xb, (0, 0, 2, 2), mode="replicate"), k.view(1, 1, 5, 1))
    x = torch.where((r(n) < 0.25 * s).view(n, 1, 1, 1), xb, x)
    # a dark band across a few images (lashes, shadow)
    rows = torch.arange(h, device=dev).view(1, 1, h, 1)
    y0 = (r(n) * (h - 8)).long().view(n, 1, 1, 1)
    hh = (3 + r(n) * 7).long().view(n, 1, 1, 1)
    band = (rows >= y0) & (rows < y0 + hh) & (r(n) < 0.15 * s).view(n, 1, 1, 1)
    x = torch.where(band, x * (r(n, 1, 1, 1) * 0.6), x)
    if glints > 0:
        m = (r(n) < 0.3 * glints).view(n, 1, 1, 1)
        cx, cy = r(n, 3, 1, 1) * w, r(n, 3, 1, 1) * h
        rad = 0.6 + r(n, 3, 1, 1) * 1.4
        xs = torch.arange(w, device=dev).view(1, 1, 1, w).float()
        ys = torch.arange(h, device=dev).view(1, 1, h, 1).float()
        spots = torch.exp(-((xs - cx) ** 2 + (ys - cy) ** 2) / (2 * rad ** 2)).amax(1, keepdim=True)
        x = torch.where(m, torch.maximum(x, spots), x)
    x = x + torch.randn_like(x) * (0.02 * s * r(n, 1, 1, 1))
    return x.clamp(0, 1), theta


def move_points(torch, p, theta):
    """Points [N,K,2] (0..1 of the input, NaN stays NaN) to where augment's slip put them: affine_grid samples the input
    at theta @ (out, 1), so a point q of the input lands at A^-1 (q - t), in -1..1 coordinates (align_corners=False)."""
    q = 2 * p - 1 - theta[:, None, :, 2]
    return (torch.einsum("nij,nkj->nki", torch.linalg.inv(theta[:, :, :2]), q) + 1) / 2


def move_pupils(torch, p, theta):
    """Pupil (or iris centre) positions [N,2] moved like the image (move_points)."""
    return move_points(torch, p.unsqueeze(1), theta).squeeze(1)


def slip_scale(torch, theta):
    """How much augment's slip enlarges the picture (a radius in the input times this): A = R / scale."""
    return torch.linalg.det(theta[:, :, :2]).abs().clamp_min(1e-6).rsqrt()


def regrid_lids(torch, fine, theta):
    """Lid curves [N,13] (v at data.LID_FINE_U, NaN unknown) moved like the image and sampled again at the same u's:
    each point moves (move_points), then each u is read off the moved polyline (linear between neighbours); NaN where the
    moved curve doesn't reach it."""
    from .data import LID_FINE_U
    fu = torch.tensor(LID_FINE_U, device=fine.device, dtype=fine.dtype)
    pts = torch.stack([fu.expand_as(fine), fine], -1)
    m = move_points(torch, pts, theta)
    a, b, va, vb = m[:, :-1, None, 0], m[:, 1:, None, 0], m[:, :-1, None, 1], m[:, 1:, None, 1]   # [N,12,1]
    ok = torch.isfinite(a) & torch.isfinite(b) & torch.isfinite(va) & torch.isfinite(vb) & (b > a)
    t = fu.view(1, 1, -1)
    inside = ok & (a <= t) & (t <= b)                                                              # [N,12,13]
    f = (t - a) / torch.where(ok, b - a, torch.ones_like(a))
    val = torch.where(inside, va + f * (vb - va), torch.zeros_like(f))
    n = inside.sum(1)
    return torch.where(n > 0, val.sum(1) / n.clamp_min(1), torch.full_like(fine, float("nan")))


def move_labels(torch, y, theta, cfg):
    """A batch's pupil, iris and lid labels moved like augment moved its images (in place; y is a copy)."""
    from .data import IRIS_R, IRIS_X, IRIS_Y, LID_LO, LID_SHUT, LID_UP, PUP_X, PUP_Y
    if cfg.get("pupil"):
        y[:, PUP_X:PUP_Y + 1] = move_pupils(torch, y[:, PUP_X:PUP_Y + 1], theta)
    if cfg.get("iris"):
        y[:, IRIS_X:IRIS_Y + 1] = move_pupils(torch, y[:, IRIS_X:IRIS_Y + 1], theta)
        y[:, IRIS_R] = y[:, IRIS_R] * slip_scale(torch, theta)
    if cfg.get("lid"):
        y[:, LID_UP:LID_LO] = regrid_lids(torch, y[:, LID_UP:LID_LO], theta)
        y[:, LID_LO:LID_SHUT] = regrid_lids(torch, y[:, LID_LO:LID_SHUT], theta)
    return y


def lid_target(torch, y):
    """The lid_curve output's target [N,10] from a label batch (torch or numpy): the upper then the lower lid at data.LID_U."""
    from .data import LID_AT, LID_LO, LID_UP
    up, lo = [LID_UP + i for i in LID_AT], [LID_LO + i for i in LID_AT]
    return (torch.cat if torch is not np else np.concatenate)([y[:, up], y[:, lo]], 1)


def to_net(torch, x01, eye):
    """[N,1,H,W] 0..1 + eye ids [N] -> network input; the same normalisation as data.normalise."""
    x = x01 * 255.0
    m = x.mean(dim=(2, 3), keepdim=True)
    sd = x.var(dim=(2, 3), keepdim=True, unbiased=False).sqrt().clamp_min(4.0)
    return torch.cat([(x - m) / sd, eye.view(-1, 1, 1, 1).expand_as(x)], 1)


# ----------------------------------------------------------------------------------------------- loss
def _wmean(torch, l, w):
    """Mean of per-image losses l weighted by w (NaN weight = 1)."""
    w = torch.nan_to_num(w, nan=1.0)
    return (l * w).sum() / w.sum().clamp_min(1e-9)


def _position_terms(torch, F, pred, y, cfg, vis_col, cols, w_col, pos_w, vis_w):
    """A head's (position..., logit) loss: smooth L1 on the labelled visible frames, BCE on its visibility; each image
    weighted by its label's weight column (a finder's label counts less than a mark)."""
    total = pred.sum() * 0.0
    vis, xy, w = y[:, vis_col], y[:, cols], y[:, w_col]
    pm = (vis > 0.5) & ~torch.isnan(xy).any(1)
    n = len(cols)
    if pm.any():
        total = total + pos_w * 10.0 * _wmean(torch, F.smooth_l1_loss(pred[pm, :n], xy[pm], beta=0.02,
                                                                        reduction="none").mean(1), w[pm])
    vm = ~torch.isnan(vis)
    if vm.any() and vis_w > 0:
        total = total + vis_w * _wmean(torch, F.binary_cross_entropy_with_logits(pred[vm, n], vis[vm], reduction="none"),
                                       w[vm])
    return total


def loss_fn(torch, F, out, y, gaze_scale, cfg=None, gw=None):
    """Gaze (with its log variance), eyelid, squint, wide and brows; with a pupil head (cfg "pupil"), the pupil position on
    the frames where it is visible, its visibility where it is labelled, and (cfg "couple") a hidden pupil's gaze
    logvar pushed up to LV_HIDDEN, so the live engine stops trusting that eye; with an iris head (cfg "iris") the same for
    the iris circle (centre and radius); with a lid head (cfg "lid") the lid curves where they are known. The heads' outputs
    follow the first seven in that order (model.EyeNet). gw: per image weight of its gaze terms (gaze_weights), a weighted
    mean over the batch's gaze images; None: all 1."""
    gaze, logvar, op, sq, wd, bu, bd = out[:7]
    t = y[:, 0:2] / gaze_scale
    gm = (y[:, 6] > 0.5) & ~torch.isnan(t).any(1)
    total = gaze.sum() * 0.0
    if gm.any():
        g, tt, lv = gaze[gm], t[gm], logvar[gm]
        nll = 0.5 * ((g - tt) ** 2 * torch.exp(-lv) + lv).sum(1)     # how sure it is, per image (weighs the eyes live)
        l1 = F.smooth_l1_loss(g, tt, beta=0.05, reduction="none").sum(1)
        k = gw[gm] if gw is not None else torch.ones_like(l1)
        k = k / k.sum().clamp_min(1e-9)
        total = total + 0.25 * (k * nll).sum() + 5.0 * (k * l1).sum()
    for pred, col, w in ((op, 2, 3.0), (sq, 3, 1.5), (wd, 4, 1.5), (bu, 8, 1.0), (bd, 9, 1.0)):
        tt = y[:, col]
        m = ~torch.isnan(tt)
        if m.any():
            total = total + w * F.smooth_l1_loss(pred[m, 0], tt[m].clamp(0, 1), beta=0.1)
    k = 7
    if cfg and cfg.get("pupil") and len(out) > k:
        from .data import PUP_VIS, PUP_W, PUP_X, PUP_Y
        total = total + _position_terms(torch, F, out[k], y, cfg, PUP_VIS, list(range(PUP_X, PUP_Y + 1)), PUP_W,
                                        cfg["pupil_w"], cfg["pupil_vis"])
        k += 1
    if cfg and cfg.get("iris") and len(out) > k:
        from .data import IRIS_R, IRIS_VIS, IRIS_W, IRIS_X
        total = total + _position_terms(torch, F, out[k], y, cfg, IRIS_VIS, list(range(IRIS_X, IRIS_R + 1)), IRIS_W,
                                        cfg["iris_w"], cfg["iris_vis"])
        k += 1
    if cfg and cfg.get("lid") and len(out) > k:
        from .data import LID_CENTRE, LID_SHUT, LID_W
        pred, t = out[k], lid_target(torch, y)
        m = torch.isfinite(t)
        if m.any():
            l = F.smooth_l1_loss(pred, torch.where(m, t, pred.detach()), beta=0.02, reduction="none")
            w = torch.nan_to_num(y[:, LID_W], nan=1.0)[:, None] * m
            total = total + cfg["lid_w"] * 10.0 * (l * w).sum() / w.sum().clamp_min(1e-9)
        # a shut eye: the lids meet at the centre u's, wherever they are (only their difference is trained)
        sm = y[:, LID_SHUT] > 0.5
        if sm.any():
            c = list(LID_CENTRE)
            gap = pred[sm][:, [5 + i for i in c]] - pred[sm][:, c]
            total = total + cfg["lid_w"] * 10.0 * F.smooth_l1_loss(gap, torch.zeros_like(gap), beta=0.02)
        k += 1
    if cfg and cfg.get("present") and len(out) > k:
        from .data import NO_EYE_PHASE, PHASE, PHASE_ID
        none = y[:, PHASE] == PHASE_ID[NO_EYE_PHASE]
        w = 1.0 + (PRESENT_NEG_W - 1.0) * none.float()
        bce = F.binary_cross_entropy_with_logits(out[k][:, 0], (~none).float(), reduction="none")
        total = total + cfg["present_w"] * (w * bce).sum() / w.sum()
        k += 1
    if cfg and cfg.get("couple", 0) > 0:
        hm = y[:, 13] < 0.5
        if hm.any():
            total = total + cfg["couple"] * F.relu(LV_HIDDEN - logvar[hm].mean(1)).mean()
    return total


GAZE_BIN_DEG = 2.5     # gaze_weights: the size of one gaze spot
GAZE_CAP_MULT = 4.0    # ... and the most of the gaze loss one spot may carry, in units of the 90th-percentile spot


def gaze_weights(Y, w):
    """Per image weight of its gaze in the loss, so no one spot outweighs the rest. Every eyelid, squint, wide, wink and
    blink prompt and every calibration section is at the centre dot, and sample_weights draws those up to 6 times more
    often: on the user's recordings one 2.5 degree spot at the centre carried 41 % of the gaze loss (the next 4 %), while
    nothing at all was recorded 3 to 10 degrees out. The model then pulled any gaze it was unsure of onto the centre, a
    dead zone around (0, 0). Here a spot's share of the drawn gaze weight (w) is capped at GAZE_CAP_MULT times the
    90th-percentile spot's; images in a spot over the cap get their gaze weight scaled down to it (never up). Images
    without a gaze label get 1 (unused)."""
    gw = np.ones(len(Y), np.float32)
    gm = (Y[:, 6] > 0.5) & np.isfinite(Y[:, :2]).all(1)
    if gm.sum() < 2:
        return gw
    keys = np.floor(Y[gm, :2] / GAZE_BIN_DEG).astype(np.int64)
    _, inv = np.unique(keys, axis=0, return_inverse=True)
    inv = inv.reshape(-1)
    mass = np.bincount(inv, weights=w[gm])
    share = mass / mass.sum()
    cap = GAZE_CAP_MULT * float(np.percentile(share, 90))
    gw[gm] = np.minimum(1.0, cap / np.maximum(share[inv], 1e-12)).astype(np.float32)
    return gw


def sample_weights(Y):
    """Rare kinds of image (closed, half closed, squint, wide, brows) are drawn more often."""
    w = np.ones(len(Y), np.float64)
    op = np.nan_to_num(Y[:, 2], nan=1.0)
    groups = [op < 0.3, (op >= 0.3) & (op < 0.8), np.nan_to_num(Y[:, 3]) > 0.3, np.nan_to_num(Y[:, 4]) > 0.3,
              np.nan_to_num(Y[:, 8]) > 0.3, np.nan_to_num(Y[:, 9]) > 0.3]
    for g in groups:
        k = int(g.sum())
        if k:
            w[g] *= min(6.0, max(1.0, 0.12 * len(Y) / k))
    return w / w.sum()


# ----------------------------------------------------------------------------------------------- metrics
def evaluate(P, Y, phases, pupil_px=None):
    """Held-out scores. P: gaze [N,2] degrees, open/squint/wide/brow_up/brow_down [N], optionally logvar [N,2], pupil
    [N,3], iris [N,4] and lid [N,10]. pupil_px: camera pixels per unit of the input (the crop's side), to state the pupil,
    iris and lid errors in camera pixels. Returns (metrics, detail)."""
    from .data import IRIS_R, IRIS_VIS, IRIS_X, IRIS_Y, LID_SHUT, PUP_VIS, PUP_X, PUP_Y
    pid = {p: i for i, p in enumerate(phases)}
    ph = Y[:, 7].astype(int)
    onset = Y[:, 10] > 0.5
    gm = (Y[:, 6] > 0.5) & ~np.isnan(Y[:, 0:2]).any(1) & np.isin(ph, [pid[p] for p in GAZE_PHASES]) & ~onset
    err = np.hypot(*(P["gaze"] - Y[:, 0:2]).T)

    def mean(a):
        return float(np.mean(a)) if len(a) else None
    m = {"gaze_err_deg": mean(err[gm]), "gaze_err_deg_p90": float(np.percentile(err[gm], 90)) if gm.any() else None}
    t = Y[:, 2]
    om = ~np.isnan(t) & ~onset
    m["openness_err"] = mean(np.abs(P["open"][om] - t[om]))
    bm = om & ((t < 0.15) | (t > 0.85))
    m["blink_accuracy"] = mean(((P["open"][bm] < 0.5) == (t[bm] < 0.5)).astype(np.float64))
    for key, col, name in (("squint_err", 3, "squint"), ("wide_err", 4, "wide"), ("brow_up_err", 8, "brow_up"),
                           ("brow_down_err", 9, "brow_down")):
        mm = ~np.isnan(Y[:, col]) & ~onset
        m[key] = mean(np.abs(P[name][mm] - Y[mm, col]))
    fix = gm & np.isin(ph, [pid["grid"], pid["grid_edge"], pid["grid_inner"], pid["grid_check"]])
    ecc = np.hypot(Y[:, 0], Y[:, 1])
    d = {"fixation_err_deg": mean(err[fix]), "pursuit_err_deg": mean(err[gm & (ph == pid["pursuit"])]),
         "fixation_err_by_eccentricity": {f"{a}-{b}" if b < 90 else f"{a}+": mean(err[fix & (ecc >= a) & (ecc < b)])
                                          for a, b in ((0, 10), (10, 20), (20, 25), (25, 90))},
         "yaw_err_deg": mean(np.abs(P["gaze"][fix, 0] - Y[fix, 0])), "pitch_err_deg": mean(np.abs(P["gaze"][fix, 1] - Y[fix, 1]))}
    # the headset pushed around while the eye stays on the dot: how well gaze holds up through a slip
    slip = gm & (ph == pid["slip_push"])
    d["slip_err_deg"] = mean(err[slip])
    d["slip_frames"] = int(slip.sum())
    wink = np.isin(ph, [pid["wink_left"], pid["wink_right"]]) & (np.nan_to_num(t) > 0.5)
    d["wink_open_eye"] = mean(P["open"][wink & ~onset])
    d["wink_onset_open_eye"] = mean(P["open"][wink & onset])
    for key, name in (("near_err_deg", "grid_near"), ("bright_err_deg", "grid_bright"), ("saccade_err_deg", "saccade")):
        d[key] = mean(err[gm & (ph == pid[name])])
    sm = np.isin(ph, [pid[p] for p in SMILE_PHASES]) & ~onset
    so = sm & ~np.isnan(t) & (t > 0.5)              # the open (not winking) eyes of smiles and laughs
    d["smile_openness"] = mean(P["open"][so])
    d["smile_openness_err"] = mean(np.abs(P["open"][so] - t[so]))
    d["smile_read_closed"] = mean((P["open"][so] < 0.35).astype(np.float64))
    sq_ok = sm & ~np.isnan(Y[:, 3])
    d["smile_squint_err"] = mean(np.abs(P["squint"][sq_ok] - Y[sq_ok, 3]))
    sg = (Y[:, 6] > 0.5) & ~np.isnan(Y[:, 0:2]).any(1) & sm
    d["smile_gaze_err_deg"] = mean(err[sg])
    # gaze while squinting at the dot: all of it, and the hard half (the model's own squint reading over 0.65)
    qg = (Y[:, 6] > 0.5) & ~np.isnan(Y[:, 0:2]).any(1) & np.isin(ph, [pid[p] for p in ("squint", "slow_squint")]) & ~onset
    d["squint_gaze_err_deg"] = mean(err[qg])
    d["squint_gaze_hard_err_deg"] = mean(err[qg & (P["squint"] > 0.65)])
    d["squint_gaze_frames"] = int(qg.sum())
    tilt = np.isin(ph, [pid["wink_left_tilt"], pid["wink_right_tilt"]]) & ~onset
    d["wink_tilt_open_eye"] = mean(P["open"][tilt & (np.nan_to_num(t) > 0.5)])
    d["wink_tilt_shut_eye"] = mean(P["open"][tilt & (np.nan_to_num(t, nan=1.0) < 0.5)])
    # the expressions: what each reads when its prompt says it is on, and when the prompt says it is off (held-out prompts only)
    for name, col in (("wide", 4), ("squint", 3), ("brow_up", 8), ("brow_down", 9)):
        lab = Y[:, col]
        on = ~np.isnan(lab) & (lab > 0.5) & ~onset
        off = ~np.isnan(lab) & (lab < 0.1) & ~onset
        d[name + "_on_prompt"] = mean(P[name][on])
        d[name + "_off_prompt"] = mean(P[name][off])
        d[name + "_on_frames"] = int(on.sum())
    sq = ph == pid["squint"]
    d["squint_openness"] = mean(P["open"][sq])
    d["squint_read_closed"] = mean((P["open"][sq] < 0.35).astype(np.float64))
    d["squint_value"] = mean(P["squint"][sq])
    if P.get("logvar") is not None:
        # how the live gate (GATE_LOGVAR) treats the eye: drops on gaze frames are the "confidence 0" failures
        lv = P["logvar"].mean(1)
        shut = (Y[:, 13] < 0.5) & ~onset
        d["gate_drop_gaze"] = mean((lv[gm] > GATE_LOGVAR).astype(np.float64))
        d["gate_drop_hidden"] = mean((lv[shut] > GATE_LOGVAR).astype(np.float64))
        d["logvar_gaze"] = mean(lv[gm])
        d["logvar_hidden"] = mean(lv[shut])
    px, unit = (pupil_px, "_px") if pupil_px else (1.0, "")
    vis = Y[:, PUP_VIS]
    pm = (vis > 0.5) & ~np.isnan(Y[:, PUP_X:PUP_Y + 1]).any(1)
    d["pupil_frames"] = int(pm.sum())
    if P.get("pupil") is not None and pm.any():
        e = np.hypot(*(P["pupil"][pm, :2] - Y[pm, PUP_X:PUP_Y + 1]).T) * px
        d["pupil_err" + unit] = float(e.mean())
        d["pupil_err" + unit + "_p90"] = float(np.percentile(e, 90))
        vm = ~np.isnan(vis)
        d["pupil_visible_accuracy"] = mean(((P["pupil"][vm, 2] > 0) == (vis[vm] > 0.5)).astype(np.float64))
    vis = Y[:, IRIS_VIS]
    im = (vis > 0.5) & ~np.isnan(Y[:, IRIS_X:IRIS_R + 1]).any(1)
    d["iris_frames"] = int(im.sum())
    if P.get("iris") is not None and im.any():
        e = np.hypot(*(P["iris"][im, :2] - Y[im, IRIS_X:IRIS_Y + 1]).T) * px
        d["iris_err" + unit] = float(e.mean())
        d["iris_err" + unit + "_p90"] = float(np.percentile(e, 90))
        d["iris_r_err" + unit] = float(np.mean(np.abs(P["iris"][im, 2] - Y[im, IRIS_R]))) * px
        vm = ~np.isnan(vis)
        d["iris_visible_accuracy"] = mean(((P["iris"][vm, 3] > 0) == (vis[vm] > 0.5)).astype(np.float64))
    if P.get("present") is not None:
        # the present head: eye frames (every phase but no_eye, a shut eye too) read as there, no-eye frames as not there
        none = ph == pid["no_eye"]
        d["present_eye"] = mean((P["present"][~none] > 0).astype(np.float64))
        d["present_none"] = mean((P["present"][none] <= 0).astype(np.float64))
        d["present_none_frames"] = int(none.sum())
    lt = lid_target(np, Y)
    lm = np.isfinite(lt)
    d["lid_frames"] = int(lm.any(1).sum())
    if P.get("lid") is not None and lm.any():
        e = np.abs(P["lid"] - np.nan_to_num(lt)) * px
        d["lid_err" + unit] = float(e[lm].mean())
        for name, sl in (("upper", slice(0, 5)), ("lower", slice(5, 10))):
            k = lm[:, sl]
            d[f"lid_{name}_err{unit}"] = float(e[:, sl][k].mean()) if k.any() else None
    if P.get("lid") is not None:
        d["openness_from_lids"] = lid_openness_report(P, Y, phases, px)
        shut = Y[:, LID_SHUT] > 0.5
        d["lid_shut_gap" + unit] = mean(lid_gap(P["lid"])[shut] * px)
    return m, d


def lid_gap(lid):
    """The lid head's gap [N]: lower minus upper lid, mean over data.LID_CENTRE (input units)."""
    from .data import LID_CENTRE
    c = list(LID_CENTRE)
    return (lid[:, [5 + i for i in c]] - lid[:, c]).mean(1)


def lid_openness_report(P, Y, phases, px=1.0):
    """Openness from the lid curves next to the openness output, against the steps' openness labels, per OPEN_GROUPS
    group and over all of them: the lid gap over the same eye's open_relaxed median gap (held-out frames; without any,
    its frames labelled 0.95 or more), clipped to 0..1. {group: {"frames", "lid_err", "head_err"}} plus each eye's
    reference gap ("left_open_gap_px", "right_open_gap_px"), or None without a reference."""
    pid = {p: i for i, p in enumerate(phases)}
    ph, t, onset = Y[:, 7].astype(int), Y[:, 2], Y[:, 10] > 0.5
    gap = lid_gap(P["lid"])
    lo = np.full(len(Y), np.nan)
    refs = {}
    for e in (0, 1):
        me = Y[:, 5] == e
        ref = me & (ph == pid["open_relaxed"]) & ~onset
        if ref.sum() < 10:
            ref = me & (np.nan_to_num(t) >= 0.95) & ~onset
        if ref.sum() < 10:
            continue
        g0 = float(np.median(gap[ref]))
        if g0 <= 1e-3:
            continue
        refs[("left", "right")[e] + "_open_gap" + ("_px" if px != 1.0 else "")] = g0 * px
        lo[me] = np.clip(gap[me] / g0, 0.0, 1.0)
    if not refs:
        return None
    out = dict(refs)
    labelled = ~np.isnan(t) & ~onset & ~np.isnan(lo)
    for name, members in list(OPEN_GROUPS.items()) + [("all", sum(OPEN_GROUPS.values(), ()))]:
        k = labelled & np.isin(ph, [pid[p] for p in members])
        out[name] = {"frames": int(k.sum()),
                     "lid_err": float(np.mean(np.abs(lo[k] - t[k]))) if k.any() else None,
                     "head_err": float(np.mean(np.abs(P["open"][k] - t[k]))) if k.any() else None}
    return out


def describe_openness(r):
    """'blinks 0.05 vs 0.08, ...': openness error from the lids vs from the openness output, per group."""
    if not r:
        return ""
    parts = [f"{g} {r[g]['lid_err']:.2f} vs {r[g]['head_err']:.2f}" for g in list(OPEN_GROUPS) + ["all"]
             if r.get(g) and r[g]["lid_err"] is not None]
    return ", ".join(parts)


def describe_detail(d):
    """The held-out detail worth a line in the log: fixation, pursuit and slip gaze, and the pupil, iris and lid errors."""
    parts = []
    for key, name, fmt in (("fixation_err_deg", "fixation", "{:.2f}°"), ("pursuit_err_deg", "pursuit", "{:.2f}°"),
                           ("slip_err_deg", "headset pushed", "{:.2f}°"), ("near_err_deg", "near", "{:.2f}°"),
                           ("bright_err_deg", "bright", "{:.2f}°"), ("saccade_err_deg", "saccades", "{:.2f}°"),
                           ("smile_gaze_err_deg", "smiling", "{:.2f}°"), ("squint_gaze_err_deg", "squinting", "{:.2f}°"),
                           ("squint_gaze_hard_err_deg", "hard squint", "{:.2f}°"), ("smile_openness_err", "smile eyelid", "{:.2f}"),
                           ("smile_squint_err", "smile squint", "{:.2f}"), ("wide_on_prompt", "wide on its prompts", "{:.2f}"),
                           ("brow_up_on_prompt", "brows up on theirs", "{:.2f}"), ("pupil_err_px", "pupil", "{:.1f} px"),
                           ("iris_err_px", "iris", "{:.1f} px"), ("lid_err_px", "lids", "{:.1f} px")):
        if d.get(key) is not None:
            parts.append(f"{name} {fmt.format(d[key])}")
    return ", ".join(parts)


def score_of(m):
    """One number to compare models (lower is better): gaze degrees + weighted eyelid / squint / wide errors."""
    if not m or m.get("gaze_err_deg") is None:
        return 99.0
    s = m["gaze_err_deg"]
    for k, w in (("openness_err", 10), ("squint_err", 5), ("wide_err", 5)):
        if m.get(k) is not None:
            s += w * m[k]
    return s


def held_out_steps(rows):
    """The prompts (step indexes) a recording holds out to test on. A kind of prompt (phase) recorded 3 or more times holds out
    its 3rd, 8th, 13th... prompt, so every such expression is tested on prompts the model has not seen: by step number
    (step_index % 5 == 2, still the rule for a rarer kind) the 5 wide prompts of one recording all fell outside the held-out set,
    and wide was never tested."""
    kind_of = {}
    for r in rows:
        kind_of.setdefault(int(r.get("step_index") or 0), r.get("phase", ""))
    by_kind = {}
    for step, kind in sorted(kind_of.items()):
        by_kind.setdefault(kind, []).append(step)
    # A recording asks for the headset off once. Held out, that one prompt would leave the held-out pass no frames without
    # an eye to learn "no eye" from, so it always stays in training.
    return {step for kind, steps in by_kind.items() if not (kind == "no_eye" and len(steps) == 1) for k, step in enumerate(steps)
            if (k % 5 == 2 if len(steps) >= 3 else step % 5 == 2)}


def keep_no_eye_in_training(train, held, phase_col, no_eye):
    """The whole-recording split: (train parts, held-out part). When the held-out recording is the only one with frames of an
    empty headset, held out whole they would leave the held-out pass none to learn "no eye" from: those frames alone move to
    training (the pass is then not tested on them), the rest stays held out. Parts are (images, labels)."""
    X, Y = held
    none = Y[:, phase_col] == no_eye
    if not none.any() or any((part[1][:, phase_col] == no_eye).any() for part in train):
        return train, held
    return train + [(X[none], Y[none])], (X[~none], Y[~none])


def phase_scores(P, Y, phases):
    """How hard each kind of prompt still is (1.0 = about the target: 2° of gaze, 0.08 of eyelid / squint / wide), for
    top-up sessions: per image the worst of its errors over its target, averaged per prompt kind."""
    ph = Y[:, 7].astype(int)
    gaze = (Y[:, 6] > 0.5) & ~np.isnan(Y[:, 0:2]).any(1)
    e = np.where(gaze, np.nan_to_num(np.hypot(*(P["gaze"] - Y[:, 0:2]).T)) / 2.0, 0.0)
    for col, name, tgt in ((2, "open", 0.08), (3, "squint", 0.08), (4, "wide", 0.08), (8, "brow_up", 0.1),
                           (9, "brow_down", 0.1)):
        ok = ~np.isnan(Y[:, col])
        e = np.where(ok, np.maximum(e, np.abs(P[name] - np.nan_to_num(Y[:, col])) / tgt), e)
    out = {}
    for p in np.unique(ph):
        sel = (ph == p) & (Y[:, 10] < 0.5)
        if sel.sum() >= 20:
            out[phases[p]] = float(e[sel].mean())
    return out


def describe(m):
    def f(v, fmt):
        return "n/a" if v is None else fmt.format(v)
    return (f"gaze error {f(m.get('gaze_err_deg'), '{:.2f}')}° (90% under {f(m.get('gaze_err_deg_p90'), '{:.1f}')}°), "
            f"blink {f(m.get('blink_accuracy') and m['blink_accuracy'] * 100, '{:.0f}')}% right, "
            f"eyelid error {f(m.get('openness_err'), '{:.2f}')}, squint {f(m.get('squint_err'), '{:.2f}')}, "
            f"wide {f(m.get('wide_err'), '{:.2f}')}")


def summary(Y):
    g = int(np.nansum(Y[:, 6]))
    o = int(np.sum(~np.isnan(Y[:, 2])))
    return (f"{len(Y)} images: {g} with gaze, {o} with eyelid labels ({int(np.sum(Y[:, 2] < 0.2))} closed), "
            f"{int(np.sum(Y[:, 3] > 0.5))} squint, {int(np.sum(Y[:, 4] > 0.5))} wide")


# ----------------------------------------------------------------------------------------------- trainer
class Stopped(Exception):
    pass


class Trainer:
    def __init__(self, args):
        import torch
        import torch.nn.functional as F
        from . import data, export, model
        self.torch, self.F, self.data, self.export, self.model_mod = torch, F, data, export, model
        self.args = args
        self.out = Path(args.out)
        self.cfg = dict(DEFAULTS)
        self.cfg["size"] = args.size
        self.cfg["batch"] = args.batch_size
        if args.epochs:
            self.cfg["epochs"] = args.epochs
        if args.pupil_weight is not None:
            self.cfg["pupil_w"] = args.pupil_weight
        if args.couple is not None:
            self.cfg["couple"] = args.couple
        self.cfg["auto_w"] = args.auto_weight if args.auto_weight is not None else data.AUTO_W
        self.pupil_info, self.pupil_px, self.shape_info = None, None, None
        self.left_out, self.left_out_info = {}, []      # session name -> {(step index, eye id)}; and for model_meta.json
        self.stop_file = self.out / "stop_training"
        self.device = torch.device("cuda" if torch.cuda.is_available() and not args.cpu else "cpu")
        self.round = 0
        self.total = 0
        self.best_metrics = None

    # ------------------------------------------------------------------ helpers
    def say(self, s):
        print(s, flush=True)

    def status(self, state, message, **kw):
        self.export.write_status(self.out, state=state, epoch=self.round, total_epochs=self.total,
                                 metrics=self.best_metrics or {}, message=message, **kw)

    def check_stop(self):
        if self.stop_file.exists():
            raise Stopped()

    def predict(self, model, X, E, bs=1024):
        torch = self.torch
        model.eval()
        outs = []
        with torch.no_grad():
            for i in range(0, len(X), bs):
                xb = torch.from_numpy(X[i:i + bs]).to(self.device).float().unsqueeze(1) / 255.0
                eb = torch.from_numpy(E[i:i + bs]).to(self.device)
                outs.append([t.float().cpu().numpy() for t in model(to_net(torch, xb, eb))])
        c = dict(zip(model.outputs, (np.concatenate([o[k] for o in outs]) for k in range(len(outs[0])))))
        mm = self.model_mod
        return {"gaze": c["gaze"] * mm.GAZE_SCALE_DEG, "logvar": c["gaze_logvar"], "open": c["openness"][:, 0],
                "squint": c["squint"][:, 0], "wide": c["wide"][:, 0], "brow_up": c["brow_up"][:, 0],
                "brow_down": c["brow_down"][:, 0], "pupil": c.get(mm.PUPIL_OUTPUT), "iris": c.get(mm.IRIS_OUTPUT),
                "lid": c.get(mm.LID_OUTPUT),
                "present": c[mm.PRESENT_OUTPUT][:, 0] if mm.PRESENT_OUTPUT in c else None}

    # ------------------------------------------------------------------ data
    def load(self):
        a, d = self.args, self.data
        def marks(p):
            return Path(a.marks) / Path(p).name / d.MANUAL_FILE if a.marks else None
        auto = a.auto_labels == "on"
        own = [d.Session(p, a.ipd, marks(p), auto) for p in d.find_sessions(a.data)]
        extra = [d.Session(p, a.ipd, marks(p), auto) for p in d.find_sessions(*a.extra_data)] if a.extra_data else []
        incomplete = [s.name for s in own + extra if not s.complete]
        if incomplete:
            self.say(f"Left out {len(incomplete)} incomplete recording{'s' if len(incomplete) > 1 else ''} (stopped before the end): {', '.join(incomplete)}")
        own = [s for s in own if s.rows and s.complete]
        extra = [s for s in extra if s.rows and s.complete and s.name not in {o.name for o in own}]
        if not own:
            return False
        full = [s for s in own if s.full]
        self.val = full[-1] if len(full) >= 2 else None
        train_sessions = [s for s in own if s is not self.val] + extra
        # line the recordings up to one reference per eye (held out too: live tracking lines it up the same way)
        self.slip_refs, self.slip_offsets = self.align(own + extra)
        # eye crop, from the training recordings only
        if a.crop_rect:
            self.crop = dict(a.crop_rect)
        elif a.crop == "full":
            self.crop = dict(d.FULL_CROP)
        elif a.crop == "default":
            self.crop = dict(d.DEFAULT_CROP)
        else:
            self.crop = d.auto_crop([s for s in train_sessions])
        self.frame = None
        opts = {"squint_open": self.cfg["squint_open"], "wink_onset": self.cfg["wink_onset"],
                "squint_gaze": self.cfg["squint_gaze"], "blink_labels": a.blinks == "on", "auto_w": self.cfg["auto_w"]}
        self.arrays = {}
        for s in own + extra:
            self.check_stop()
            X, Y, G = s.load(self.cfg["size"], self.crop, opts)
            self.arrays[s.name] = (X, Y, G)
            if self.frame is None and s.rows:
                g = s.decode(s.rows[:1])[0]
                if g is not None:
                    self.frame = g.shape
        self.own, self.extra = own, extra
        if a.screen == "on":
            self.screen(own + extra)
        if self.crop:
            self.say("Eye crop: left [" + ", ".join(f"{v:.3f}" for v in self.crop["left"]) + "], right ["
                     + ", ".join(f"{v:.3f}" for v in self.crop["right"]) + f"] ({'custom' if a.crop_rect else a.crop}).")
        # held-out split
        if self.val is not None:
            tr, held = keep_no_eye_in_training([self.arrays[s.name][:2] for s in train_sessions],
                                               self.arrays[self.val.name][:2], d.PHASE, d.PHASE_ID[d.NO_EYE_PHASE])
            va = [held]
            self.val_desc = {"kind": "session", "sessions": [self.val.name]}
        else:
            tr, va = [], []
            for s in own:
                X, Y, G = self.arrays[s.name]
                hold = np.isin(G, sorted(held_out_steps(s.rows)))   # whole prompts: a prompt's frames are near copies of each other
                tr.append((X[~hold], Y[~hold]))
                va.append((X[hold], Y[hold]))
            tr += [self.arrays[s.name][:2] for s in extra]
            self.val_desc = {"kind": "steps", "sessions": [s.name for s in own],
                             "rule": "a kind of prompt with 3 or more prompts: its 3rd, 8th, 13th...; fewer: step_index % 5 == 2"}

        def cat(parts):
            parts = [p for p in parts if len(p[0])]
            if not parts:
                return np.zeros((0, self.cfg["size"], self.cfg["size"]), np.uint8), np.zeros((0, d.NCOL), np.float32)
            return np.concatenate([p[0] for p in parts]), np.concatenate([p[1] for p in parts])
        self.Xtr, self.Ytr = cat(tr)
        self.Xva, self.Yva = cat(va)
        self.Xall, self.Yall = cat([self.arrays[s.name][:2] for s in own + extra])
        self.say(f"Loaded {len(self.Yall)} new images. Training set: {summary(self.Ytr)}. Validation: {len(self.Yva)} images"
                 + (f" (session {self.val.name})" if self.val is not None else " (every 5th prompt of each kind)"))
        # the pupil head, when the user marked enough pupils
        st = [s.pupil_stats for s in own + extra if s.pupil_stats]
        self.pupil_info = {k: sum(x[k] for x in st) for k in ("marks", "frames", "visible", "dropped")} if st else None
        n_vis = int(np.sum((self.Ytr[:, d.PUP_VIS] > 0.5) & ~np.isnan(self.Ytr[:, d.PUP_X])))
        self.cfg["pupil"] = a.pupil != "off" and n_vis >= PUPIL_MIN
        if self.pupil_info:
            self.say(f"Pupil marks: {self.pupil_info['marks']} marks label {self.pupil_info['visible']} frames with a visible "
                     f"pupil and {self.pupil_info['frames'] - self.pupil_info['visible']} without "
                     f"({self.pupil_info['dropped']} left out: the eye moved or blinked)."
                     + (" Training the pupil head." if self.cfg["pupil"] else ""))
        # the iris and lid heads, when the marks' shapes and the finders' labels (labels_auto.json) hold enough of them
        st = [s.shape_stats for s in own + extra if s.shape_stats]
        self.shape_info = {k: sum(x.get(k, 0) for x in st) for k in st[0]} if st and any(any(x.values()) for x in st) else None
        n_iris = int(np.sum((self.Ytr[:, d.IRIS_VIS] > 0.5) & ~np.isnan(self.Ytr[:, d.IRIS_X])))
        n_lid = int(np.sum(np.isfinite(lid_target(np, self.Ytr)).any(1)))
        self.cfg["iris"] = a.iris != "off" and n_iris >= IRIS_MIN
        self.cfg["lid"] = a.lids != "off" and n_lid >= LID_MIN
        # counted over every recording: the held-out pass keeps the newest one out, and with it whatever only it holds (the final pass
        # trains on all of it, and the head is decided once)
        n_none = int(np.sum(self.Yall[:, d.PHASE] == d.PHASE_ID[d.NO_EYE_PHASE]))
        self.cfg["present"] = a.present != "off" and n_none >= PRESENT_MIN
        if n_none:
            self.say(f"{n_none} frames with no eye in them (the headset off the face)"
                     + (". Training the present head." if self.cfg["present"] else " (no present head: it is off)." if a.present == "off"
                        else f" (fewer than {PRESENT_MIN}, so no present head)."))
        if self.shape_info:
            si = self.shape_info
            heads = [n for n, on in (("iris", self.cfg["iris"]), ("lid", self.cfg["lid"])) if on]
            self.say(f"Iris and lid labels: iris on {si['iris_manual']} frames from your marks and {si['iris_auto']} from "
                     f"The app's finders, lids on {si['lid_manual']} and {si['lid_auto']}, pupil on {si['pupil_auto']} more "
                     f"from the finders." + (f" Training the {' and '.join(heads)} head{'s' if len(heads) > 1 else ''}."
                                             if heads else ""))
        sides = [s for s in (self._crop_side(e) for e in self.data.EYES) if s]
        self.pupil_px = float(np.mean(sides)) if sides else None
        return True

    def align(self, sessions):
        """slip.align_sessions over every recording; sets each Session's slip_offset. ({eye: Reference}, offsets)."""
        from . import slip
        self.status("loading", "Lining up the recordings...")
        refs, offsets = slip.align_sessions(sessions, log=lambda s: None)
        moved = 0
        for s in sessions:
            s.slip_offset = dict(offsets.get(s.name, {}))
            parts = [f"{e} {dx:+d}, {dy:+d} px" for e, (dx, dy) in sorted(s.slip_offset.items()) if dx or dy]
            if parts:
                moved += 1
                self.say(f"Lined up {s.name}: " + ", ".join(parts) + ".")
        self.say(f"Lined up {len(sessions)} recordings to one eye position ({moved} moved"
                 + (f"; no reference for the {' or '.join(e for e in self.data.EYES if e not in refs)} eye" if len(refs) < 2 else "")
                 + ").")
        return refs, offsets

    # ------------------------------------------------------------------ screening: prompts where the eye wasn't on the dot
    def screen(self, sessions):
        """Trains a short model on every recording and leaves out the gaze labels of the prompts (per eye) it can't fit:
        a mean error over SCREEN_MIN_DEG and over SCREEN_FACTOR times the median prompt's. Such a prompt's labels disagree
        with its images (the eye was elsewhere), so learning or scoring it only does harm."""
        d = self.data
        parts = [(s.name,) + self.arrays[s.name] for s in sessions if len(self.arrays[s.name][1])]
        if not parts:
            return
        X = np.concatenate([p[1] for p in parts])
        Y = np.concatenate([p[2] for p in parts])
        if len(Y) < 2000 or np.nansum(Y[:, d.GAZE_OK]) < 500:
            return
        self.say("Checking the recordings for prompts where the eye wasn't on the dot...")
        self.status("loading", "Checking the recordings...")
        net, _, _ = self.train(X, Y, min(SCREEN_ROUNDS, self.cfg["epochs"]), quiet=True)
        P = self.predict(net, X, Y[:, d.EYE].astype(np.float32))
        del X
        err = np.hypot(P["gaze"][:, 0] - Y[:, d.YAW], P["gaze"][:, 1] - Y[:, d.PITCH])
        groups, off = [], 0
        for name, _, Ys, Gs in parts:
            e = err[off:off + len(Ys)]
            off += len(Ys)
            # slip_push prompts are hard to fit on purpose (the face moves): never left out, and not in the median
            ok = (Ys[:, d.GAZE_OK] > 0.5) & np.isfinite(e) \
                & ~np.isin(Ys[:, d.PHASE], [d.PHASE_ID[p] for p in d.STATS_EXCLUDE])
            for st in np.unique(Gs[ok]):
                for eye in (0, 1):
                    k = ok & (Gs == st) & (Ys[:, d.EYE] == eye)
                    if k.sum() >= 10:
                        groups.append((name, int(st), eye, float(e[k].mean())))
        if not groups:
            return
        limit = max(SCREEN_MIN_DEG, SCREEN_FACTOR * float(np.median([g[3] for g in groups])))
        bad = sorted((g for g in groups if g[3] > limit), key=lambda g: -g[3])
        for name, st, eye, e in bad:
            self.left_out.setdefault(name, set()).add((st, eye))
            self.left_out_info.append({"session": name, "step": st, "eye": d.EYES[eye], "err_deg": round(e, 2)})
        for name, _, Ys, Gs in parts:
            self.mask_left_out(name, Ys, Gs)
        if bad:
            shown = ", ".join(f"{n} prompt {st} {d.EYES[eye]} eye {e:.0f}° off" for n, st, eye, e in bad[:6])
            self.say(f"Left out the gaze of {len(bad)} prompt(s) where the eye wasn't on the dot: {shown}"
                     + (", ..." if len(bad) > 6 else "") + ".")
        else:
            self.say(f"Every prompt's gaze fits (limit {limit:.1f}°).")

    def mask_left_out(self, name, Y, G):
        """Clears, in place, the gaze labels of the prompts screen() left out of session `name`."""
        d = self.data
        for st, eye in self.left_out.get(name, ()):
            k = (G == st) & (Y[:, d.EYE] == eye)
            Y[k, d.YAW] = Y[k, d.PITCH] = np.nan
            Y[k, d.GAZE_OK] = 0.0

    def _crop_side(self, eye):
        """The eye crop's side in camera pixels (the whole frame without a crop)."""
        if self.frame is None:
            return None
        h, w = self.frame[:2]
        if not self.crop:
            return (w + h) / 2.0
        _, _, cw, ch = self.data.crop_px(self.crop[eye], w, h)
        return (cw + ch) / 2.0

    # ------------------------------------------------------------------ training
    def train(self, X, Y, epochs, Xv=None, Yv=None, label="", quiet=False):
        """Trains a fresh model. With validation data: early stop, returns the best round's model and scores. quiet: no
        progress lines or status, and the rounds don't count towards the progress (the screening run)."""
        torch, F, cfg = self.torch, self.F, self.cfg
        torch.manual_seed(self.args.seed)
        rng = np.random.default_rng(self.args.seed)
        net = self.model_mod.build(cfg).to(self.device)
        ema = copy.deepcopy(net).eval() if cfg["ema"] > 0 else None
        opt = torch.optim.AdamW(net.parameters(), lr=cfg["lr"], weight_decay=cfg["wd"])
        bs = cfg["batch"]
        steps = max(20, min(400, len(Y) // bs))
        on_gpu = self.device.type == "cuda" and X.nbytes < 3e9
        Xd = torch.from_numpy(X).to(self.device) if on_gpu else X
        Yd = torch.from_numpy(Y).to(self.device)
        Ed = torch.from_numpy(Y[:, 5].astype(np.float32)).to(self.device)
        w = sample_weights(Y)
        gwd = torch.from_numpy(gaze_weights(Y, w) if self.args.gaze_balance == "on" else np.ones(len(Y), np.float32)).to(self.device)
        amp = self.device.type == "cuda"
        Ev = Yv[:, 5].astype(np.float32) if Yv is not None else None
        best = (None, None, None, 0)       # score, state, metrics, epoch
        since = 0
        for epoch in range(epochs):
            self.check_stop()
            t0 = time.perf_counter()
            lr = cfg["lr"] * (0.05 + 0.95 * 0.5 * (1 + math.cos(math.pi * epoch / epochs)))
            for g in opt.param_groups:
                g["lr"] = lr
            net.train()
            idx_all = rng.choice(len(Y), size=steps * bs, p=w)
            for s in range(steps):
                t_step = time.perf_counter()
                idx = idx_all[s * bs:(s + 1) * bs]
                it = torch.from_numpy(idx).to(self.device)
                xb = (Xd[it] if on_gpu else torch.from_numpy(X[idx]).to(self.device)).float().unsqueeze(1) / 255.0
                xb, theta = augment(torch, F, xb, cfg["aug"], cfg["glints"])
                yb = Yd[it]
                if cfg["pupil"] or cfg["iris"] or cfg["lid"]:
                    yb = move_labels(torch, yb.clone(), theta, cfg)
                with torch.autocast(device_type=self.device.type, dtype=torch.bfloat16, enabled=amp):
                    out = net(to_net(torch, xb, Ed[it]))
                loss = loss_fn(torch, F, tuple(o.float() for o in out), yb, self.model_mod.GAZE_SCALE_DEG, cfg, gwd[it])
                if not torch.isfinite(loss):
                    continue
                opt.zero_grad(set_to_none=True)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(net.parameters(), 5.0)
                opt.step()
                if ema is not None:
                    with torch.no_grad():
                        for pe, pm in zip(ema.parameters(), net.parameters()):
                            pe.lerp_(pm, 1 - cfg["ema"])
                        for be, bm in zip(ema.buffers(), net.buffers()):
                            be.copy_(bm)
                if self.args.gentle:
                    if amp:
                        torch.cuda.synchronize()
                    time.sleep(min(0.5, 2.0 * (time.perf_counter() - t_step)))
            if quiet:
                continue
            self.round += 1
            use = ema if ema is not None else net
            dt = time.perf_counter() - t0
            if Yv is not None and len(Yv):
                m, detail = evaluate(self.predict(use, Xv, Ev), Yv, self.data.PHASES, self.pupil_px)
                sc = score_of(m)
                if best[0] is None or sc < best[0] * 0.995:
                    best = (sc, copy.deepcopy(use.state_dict()), (m, detail), epoch + 1)
                    since = 0
                else:
                    since += 1
                self.say(f"Round {self.round}/{self.total} ({dt:.1f}s): " + describe(m))
                self.status("training", f"{label}round {epoch + 1}: " + describe(m), **{"pass": "heldout"})
                # the held-out error jumps from round to round while the learning rate is high: no early stop before
                # most of the schedule has run
                if epoch + 1 >= max(2, int(cfg["min_frac"] * epochs)) and since >= cfg["patience"]:
                    self.say(f"Stopping early: the held-out error has not improved for {since} rounds "
                             f"(best: round {best[3]}).")
                    break
            else:
                self.say(f"Round {self.round}/{self.total} ({dt:.1f}s): " + describe(self.best_metrics or {}))
                self.status("training", f"{label}round {epoch + 1} of {epochs}", **{"pass": "final"})
        if Yv is not None and best[1] is not None:
            use.load_state_dict(best[1])
            return use, best[2], best[3]
        return (ema if ema is not None else net), None, epochs

    # ------------------------------------------------------------------ the current model, scored on the same held-out data
    def previous_score(self):
        """(score, metrics) of the model already in --out on the held-out session, or None when it can't be compared."""
        import json
        if self.args.fresh or self.val is None:
            return None
        mp, jp = self.out / "model.onnx", self.out / "model_meta.json"
        if not (mp.exists() and jp.exists()):
            return None
        try:
            meta = json.loads(jp.read_text(encoding="utf-8"))
            if self.val.name in (meta.get("sessions") or []) or self.val.name in (meta.get("extra_sessions") or []):
                return "seen"
            import onnxruntime as ort
            sess = ort.InferenceSession(str(mp), providers=["CPUExecutionProvider"])
            size = int(meta.get("input_size", 112))
            crop = None
            if meta.get("format") == "dae-eye":
                c = meta.get("crop") or {}
                crop = {e: tuple(c[e]) for e in ("left", "right")} if c else None
            opts = {"squint_open": self.cfg["squint_open"], "wink_onset": self.cfg["wink_onset"],
                    "squint_gaze": self.cfg["squint_gaze"], "blink_labels": self.args.blinks == "on"}
            # the current model's crop moves by where the held-out face sits from ITS reference (none: not moved)
            from . import slip
            refs = {e: slip.Reference.from_json(j) for e, j in (meta.get("slip_reference") or {}).items()}
            mine = self.val.slip_offset
            self.val.slip_offset = {}
            means = slip.session_means([self.val]).get(self.val.name, {}) if any(refs.values()) else {}
            for e, ref in refs.items():
                if ref is not None and e in means and means[e].shape == ref.shape:
                    dx, dy, peak = ref.measure(means[e])
                    if peak >= slip.PEAK_MIN:
                        self.val.slip_offset[e] = (int(round(dx)), int(round(dy)))
            try:
                X, Y, G = self.val.load(size, crop, opts)
            finally:
                self.val.slip_offset = mine
            self.mask_left_out(self.val.name, Y, G)
            outs = []
            for i in range(0, len(X), 256):
                outs.append(sess.run(None, {"input": self.data.to_input(X[i:i + 256], Y[i:i + 256, 5])}))
            c = [np.concatenate([o[k] for o in outs]) for k in range(len(outs[0]))]
            scale = float(meta.get("gaze_scale_deg", 20.0))
            z = np.zeros(len(X), np.float32)
            P = {"gaze": c[0] * scale, "open": c[2][:, 0], "squint": c[3][:, 0], "wide": c[4][:, 0],
                 "brow_up": c[5][:, 0] if len(c) > 5 else z, "brow_down": c[6][:, 0] if len(c) > 6 else z}
            m, _ = evaluate(P, Y, self.data.PHASES)
            return score_of(m), m
        except Exception as exc:   # an unreadable old model is simply replaced
            self.say(f"Couldn't score the current model ({exc}).")
            return None

    # ------------------------------------------------------------------ run
    def run(self):
        torch, a = self.torch, self.args
        self.out.mkdir(parents=True, exist_ok=True)
        if self.stop_file.exists():
            self.stop_file.unlink()
        if self.device.type == "cuda":
            torch.backends.cudnn.benchmark = True
            self.say(f"Training on {torch.cuda.get_device_name(0)}")
        else:
            self.say("Training on the CPU (slow). The GPU version of PyTorch isn't installed or no GPU found.")
        if a.gentle and sys.platform == "win32":
            try:
                import ctypes
                ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x4000)
            except Exception:
                pass
        saved = False
        try:
            self.status("loading", "Loading recordings...")
            if not self.load() or len(self.Ytr) < 2000 or len(self.Yva) < 200 or np.nansum(self.Ytr[:, 6]) < 500:
                self.say("Not enough recorded data to train. Record a session first.")
                self.status("done", "Not enough recorded data to train.")
                return EXIT_NO_DATA
            E = self.cfg["epochs"]
            self.total = 2 * E
            self.say(f"Held-out pass: {len(self.Ytr)} training images, testing on {len(self.Yva)} images.")
            model1, (m1, d1), best_epoch = self.train(self.Xtr, self.Ytr, E, self.Xva, self.Yva, "held-out ")
            self.best_metrics = m1
            detail = describe_detail(d1)
            if detail:
                self.say("Held-out detail: " + detail + ".")
            lids = describe_openness(d1.get("openness_from_lids"))
            if lids:
                self.say("Held-out eyelid error, from the lid curves vs the openness output: " + lids + ".")
            P1 = self.predict(model1, self.Xva, self.Yva[:, 5].astype(np.float32))
            scores = phase_scores(P1, self.Yva, self.data.PHASES)
            skip = {"other", "brow_up", "brow_down", "slow_brow"}
            weak = [p for p, v in sorted(scores.items(), key=lambda kv: -kv[1]) if v > 1.0 and p not in skip][:4]
            new_score = score_of(m1)
            prev = self.previous_score()
            guard = {"metric": "gaze_err_deg", "new": m1.get("gaze_err_deg"), "new_score": new_score,
                     "previous": None, "previous_compared": False, "replaced": True}
            if isinstance(prev, tuple):
                guard.update(previous=prev[1].get("gaze_err_deg"), previous_score=prev[0], previous_compared=True)
                if new_score > prev[0] * 1.02:
                    self.say(f"Kept the current model: the new one is not better on the held-out recording "
                             f"({m1.get('gaze_err_deg', 0):.2f}° vs {prev[1].get('gaze_err_deg', 0):.2f}°).")
                    self.status("done", "Kept the current model (it scored better on the held-out recording).")
                    self.say("Training finished.")
                    return EXIT_KEPT
            info = {"validation": self.val_desc, "heldout": d1, "guard": guard,
                    "sessions": [s.name for s in self.own], "extra_sessions": [s.name for s in self.extra],
                    "val_images": int(len(self.Yva)), "best_epoch": int(best_epoch), "phase_scores": scores,
                    "weak_phases": weak, "play_images": 0}
            if self.pupil_info:
                info["pupil_marks"] = self.pupil_info
            if self.shape_info:
                info["shape_labels"] = self.shape_info
            if a.screen == "on":
                info["left_out_prompts"] = self.left_out_info
            # pass 2: everything, for the best number of rounds
            E2 = 0 if a.heldout_only else max(best_epoch, int(self.cfg["min_frac"] * E), min(2, E))
            self.total = self.round + E2
            try:
                if not E2:
                    raise Stopped()
                self.say(f"Final pass on all recordings: {len(self.Yall)} images, {E2} rounds.")
                model2, _, _ = self.train(self.Xall, self.Yall, E2, label="final ")
                final, n_train, epochs_done = model2, len(self.Yall), E2
            except Stopped:
                # stopped during the final pass (or --heldout-only): the held-out pass's model is a finished model too
                final, n_train, epochs_done = model1, len(self.Ytr), best_epoch
                info["sessions"] = [s.name for s in self.own if s is not self.val]
                if E2:
                    self.say("Stop requested.")
            info.update({"train_images": int(n_train), "epoch": int(epochs_done)})
            self.export.export(final, self.out, self.cfg, self.crop, self.frame, m1, info, self.slip_refs, self.slip_offsets)
            torch.save({"model": final.state_dict(), "cfg": self.cfg, "crop": self.crop}, self.out / "dae_checkpoint.pt")
            saved = True
            self.say("Saved model.onnx (live tracking picks it up automatically).")
            self.status("done", "Training finished.")
            self.say("Training finished.")
            return EXIT_OK
        except Stopped:
            self.say("Stop requested.")
            self.status("stopped", "Stopped.")
            return EXIT_OK if saved else EXIT_STOPPED


CROP_MIN = 0.3          # a custom crop is at least this fraction of the frame each way


def crop_rect_arg(text):
    """--crop-rect "x0,y0,x1,y1;x0,y0,x1,y1" (left;right, normalised to the unmirrored camera frame) -> {eye: rect}.
    Each rectangle inside 0..1 and at least CROP_MIN of the frame each way. Not square is fine: it is stretched to the
    square network input like any crop."""
    parts = text.split(";")
    if len(parts) != 2:
        raise argparse.ArgumentTypeError("needs two rectangles, left;right")
    out = {}
    for eye, part in zip(("left", "right"), parts):
        try:
            r = tuple(float(v) for v in part.split(","))
        except ValueError:
            raise argparse.ArgumentTypeError(f"the {eye} rectangle is not four numbers") from None
        if len(r) != 4 or not all(math.isfinite(v) for v in r):
            raise argparse.ArgumentTypeError(f"the {eye} rectangle is not four numbers")
        if min(r) < 0 or max(r) > 1:
            raise argparse.ArgumentTypeError(f"the {eye} rectangle reaches outside the frame (0..1)")
        if r[2] - r[0] < CROP_MIN - 1e-9 or r[3] - r[1] < CROP_MIN - 1e-9:
            raise argparse.ArgumentTypeError(f"the {eye} rectangle is smaller than {CROP_MIN:g} of the frame")
        out[eye] = r
    return out


def parser():
    """The command line (main; the self-test builds a Trainer from it too)."""
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--data", required=True, help="this headset type's recordings (sessions folder)")
    ap.add_argument("--out", required=True, help="model folder (model.onnx, model_meta.json, train_status.json)")
    ap.add_argument("--extra-data", action="append", default=[], help="more recordings to learn from (never held out)")
    ap.add_argument("--ipd", type=float, default=64.0, help="IPD in mm when a recording doesn't say")
    ap.add_argument("--epochs", type=int, default=0, help="most rounds of the held-out pass (default 40, early stop)")
    ap.add_argument("--size", type=int, default=112)
    ap.add_argument("--crop", choices=["auto", "default", "full"], default="auto")
    ap.add_argument("--crop-rect", type=crop_rect_arg, default=None, metavar="X0,Y0,X1,Y1;X0,Y0,X1,Y1",
                    help="the user's own eye crop, left;right, normalised to the camera frame (overrides --crop)")
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--batch-size", type=int, default=256, help=argparse.SUPPRESS)
    ap.add_argument("--heldout-only", action="store_true", help=argparse.SUPPRESS)   # export the held-out pass's model
    ap.add_argument("--cpu", action="store_true")
    ap.add_argument("--fresh", action="store_true", help="replace the current model even if it scores better")
    ap.add_argument("--gentle", action="store_true", help="low priority, about a third of the GPU")
    ap.add_argument("--play", default="", help=argparse.SUPPRESS)      # accepted for EyeTrainer's old arguments
    ap.add_argument("--pupil", choices=["auto", "off"], default="auto",
                    help="pupil head: trained when the recordings hold enough pupil marks (auto), or never")
    ap.add_argument("--marks", default="", help=argparse.SUPPRESS)     # read <marks>\<session>\labels_manual.json instead
    ap.add_argument("--iris", choices=["auto", "off"], default="auto",
                    help="iris head: trained when the recordings hold enough iris labels (marks or labels_auto.json), or never")
    ap.add_argument("--lids", choices=["auto", "off"], default="auto",
                    help="lid curve head: trained when the recordings hold enough lid labels, or never")
    ap.add_argument("--present", choices=["auto", "off"], default="auto",
                    help="present head (an eye in the picture or not): trained when the recordings hold enough no-eye frames, or never")
    ap.add_argument("--auto-labels", choices=["on", "off"], default="on",
                    help="use the eye finders' labels (labels_auto.json in each recording; default on)")
    ap.add_argument("--auto-weight", type=float, default=None, help=argparse.SUPPRESS)   # a finder's label vs a mark (0.3)
    ap.add_argument("--pupil-weight", type=float, default=None, help=argparse.SUPPRESS)
    ap.add_argument("--couple", type=float, default=None, help=argparse.SUPPRESS)
    ap.add_argument("--gaze-balance", choices=["on", "off"], default="on", help=argparse.SUPPRESS)   # gaze_weights (off: before)
    ap.add_argument("--screen", choices=["on", "off"], default="on",
                    help="leave out the gaze of prompts where the eye wasn't on the dot (default on)")
    ap.add_argument("--blinks", choices=["on", "off"], default="on",
                    help="label the natural-blinking prompts from the images (default on)")
    return ap


def main(argv=None):
    ap = parser()
    try:
        args = ap.parse_args(argv)
    except SystemExit as e:
        return EXIT_ERROR if e.code else EXIT_OK
    try:
        import torch  # noqa: F401
        import cv2  # noqa: F401
        import onnx  # noqa: F401
    except ImportError as exc:
        print(f"The training tools are incomplete ({exc.name} is missing). Get the training tools again.", flush=True)
        return EXIT_ERROR
    try:
        return Trainer(args).run()
    except KeyboardInterrupt:
        return EXIT_STOPPED


if __name__ == "__main__":
    sys.exit(main())
