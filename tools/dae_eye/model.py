# The app eye tracking: the eye network (model format "dae-eye" v3).
# Based on ideas from Dream Air Eye Tracking by Venti FBT LLC (its small residual eye network), used with the author's
# permission; this is the app's own implementation.
"""One small residual network for both eyes. Input [n, 2, S, S]: the normalised eye image (right eye mirrored) and a
constant channel with the eye id. Outputs, in this order (the ONNX contract):
    gaze [n,2]          yaw, pitch in units of GAZE_SCALE_DEG (right eye: mirrored yaw)
    gaze_logvar [n,2]   log variance of each (how unsure; the live engine weighs the two eyes with it)
    openness, squint, wide, brow_up, brow_down [n,1] each, 0..1
    pupil [n,3]         only with a pupil head (contract v3.1): where the pupil is in the input, x and y 0..1 from the left or
                        top edge (right eye: as mirrored), and a logit of it being visible
    iris [n,4]          only with an iris head (v3.2): the iris centre (u, v) like the pupil, its radius as a fraction of the
                        input width, and a logit of it being visible
    lid_curve [n,10]    only with a lid head (v3.2): v of the upper lid at u = LID_U, then of the lower lid at the same u's
    present [n,1]       only with a present head (v3.3): a logit of there being an eye in the picture at all (a shut eye is
                        one; the headset's gasket, headband or the room is none)
Each head has its own random numbers, so a network without it (or with it and no loss on it) trains as before.
"""
import torch
import torch.nn as nn
import torch.nn.functional as F

GAZE_SCALE_DEG = 20.0
OUTPUTS = ["gaze", "gaze_logvar", "openness", "squint", "wide", "brow_up", "brow_down"]
PUPIL_OUTPUT = "pupil"
IRIS_OUTPUT = "iris"
LID_OUTPUT = "lid_curve"
PRESENT_OUTPUT = "present"
IRIS_R0 = 0.12          # the iris head's radius starts near a typical iris (16 px of a 136 px crop)


def _head(n_out, seed):
    with torch.random.fork_rng(devices=[]):
        torch.default_generator.manual_seed(seed)
        return nn.Linear(256, n_out)


def _conv(cin, cout, stride=1, act=True):
    layers = [nn.Conv2d(cin, cout, 3, stride, 1, bias=False), nn.BatchNorm2d(cout)]
    if act:
        layers.append(nn.SiLU(inplace=True))
    return nn.Sequential(*layers)


class Residual(nn.Module):
    def __init__(self, cin, cout, stride):
        super().__init__()
        self.body = nn.Sequential(_conv(cin, cout, stride), _conv(cout, cout, 1, act=False))
        self.skip = nn.Identity() if stride == 1 and cin == cout else nn.Sequential(
            nn.Conv2d(cin, cout, 1, stride, bias=False), nn.BatchNorm2d(cout))

    def forward(self, x):
        return F.silu(self.body(x) + self.skip(x))


class EyeNet(nn.Module):
    """Stem (stride 2), four stages (the last three halve the size), a 1x1 squeeze, and a flattened map so the
    position of the iris is kept rather than averaged away."""

    def __init__(self, size=112, width=32, depth=1, pupil=False, iris=False, lid=False, present=False):
        super().__init__()
        w = width
        chans = [w, 2 * w, 4 * w, 6 * w]
        self.stem = _conv(2, w, 2)
        blocks, cin = [], w
        for i, c in enumerate(chans):
            for j in range(depth if i == 0 else depth + 1):
                blocks.append(Residual(cin, c, 2 if (j == 0 and i > 0) else 1))
                cin = c
        self.stages = nn.Sequential(*blocks)
        fm = -(-size // 16)
        self.squeeze = nn.Sequential(nn.Conv2d(cin, 32, 1, bias=False), nn.BatchNorm2d(32), nn.SiLU(inplace=True))
        self.fc = nn.Sequential(nn.Flatten(), nn.Linear(32 * fm * fm, 256), nn.SiLU(inplace=True), nn.Dropout(0.1))
        self.gaze = nn.Linear(256, 4)
        self.lids = nn.Linear(256, 5)
        # each head with its own random numbers: without its loss, the rest trains exactly as a network without the head
        self.pupil = _head(3, 0x9A91) if pupil else None
        self.iris = _head(4, 0x1815) if iris else None
        self.lid_curve = _head(10, 0x11D5) if lid else None
        self.present = _head(1, 0x93E5) if present else None

    @property
    def outputs(self):
        return OUTPUTS + [n for n, h in ((PUPIL_OUTPUT, self.pupil), (IRIS_OUTPUT, self.iris), (LID_OUTPUT, self.lid_curve),
                                         (PRESENT_OUTPUT, self.present)) if h is not None]

    def forward(self, x):
        h = self.fc(self.squeeze(self.stages(self.stem(x))))
        g = self.gaze(h)
        lids = torch.sigmoid(self.lids(h))
        out = (g[:, :2], g[:, 2:].clamp(-8, 6), lids[:, 0:1], lids[:, 1:2], lids[:, 2:3], lids[:, 3:4], lids[:, 4:5])
        if self.pupil is not None:
            p = self.pupil(h)
            out = out + (torch.cat([p[:, :2] + 0.5, p[:, 2:]], 1),)
        if self.iris is not None:
            i = self.iris(h)
            out = out + (torch.cat([i[:, :2] + 0.5, i[:, 2:3] + IRIS_R0, i[:, 3:]], 1),)
        if self.lid_curve is not None:
            out = out + (self.lid_curve(h) + 0.5,)
        if self.present is not None:
            out = out + (self.present(h),)
        return out


def build(cfg):
    return EyeNet(size=cfg["size"], width=cfg.get("width", 32), depth=cfg.get("depth", 1), pupil=bool(cfg.get("pupil")),
                  iris=bool(cfg.get("iris")), lid=bool(cfg.get("lid")), present=bool(cfg.get("present")))
