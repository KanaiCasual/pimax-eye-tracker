# The app eye model contract (format `dae-eye`, version 3, with the optional v3.1 pupil output and v3.2 iris and lid outputs)

This is the contract between the app's own trainer (`tools/dae_eye/`) and the app's live engine (`EyeModel`, `EyePreprocess`, `EyeTrainer`, `EyeToolchain`).

**Status:**
- Test vectors are in `%TEMP%\dae-eye-acc\contract\`.
- The reference implementation is `tools/dae_eye/data.py` (`crop_px`, `prep_eye`, `normalise`, `to_input`).
- The trainer is being written now. Everything below is binding unless marked *(may still change)*.

## 1. Telling the two model kinds apart

Read `model_meta.json` next to `model.onnx`:

| meta | kind | live preprocessing |
|---|---|---|
| no `"format"` key (the original's train.py, `"version": 2`) | **v2** | as today: the whole frame goes through INTER_AREA to `input_size`; the right eye is mirrored |
| `"format": "dae-eye"`, `"version": 3` | **v3** | crop per eye (§3), then the same steps as v2 |
| `"format": "dae-eye"`, `"version"` 3.x (3, 3.2) | **v3** (with optional outputs, §8, §9) | as v3 |
| `"format": "dae-eye"`, `floor("version")` > 3 | unknown | don't load; log "This eye model needs a newer the app." |

Old v2 models must keep running unchanged. The ONNX graph contract (names, shapes, output meaning) is identical for v2 and v3. Only the preprocessing differs, and only by the crop.

## 2. `model_meta.json` v3

```json
{
  "format": "dae-eye",
  "version": 3,
  "trainer": "dae_eye 1",
  "exported": "2026-12-12 10:41:07",
  "input_size": 112,
  "input": {"name": "input", "shape": ["n", 2, 112, 112], "dtype": "float32", "channels": ["image", "eye_id"]},
  "right_eye_mirrored": true,
  "crop": {"left": [0.0, 0.0, 0.68, 0.68], "right": [0.32, 0.0, 1.0, 0.68]},
  "crop_frame": [200, 200],
  "crop_px": {"left": [0, 0, 136, 136], "right": [64, 0, 136, 136]},
  "resize": "area",
  "normalise": "per_image_std4",
  "gaze_scale_deg": 20.0,
  "outputs": {"gaze": [2], "gaze_logvar": [2], "openness": [1], "squint": [1], "wide": [1], "brow_up": [1], "brow_down": [1]},
  "metrics": {"gaze_err_deg": 2.1, "gaze_err_deg_p90": 3.9, "openness_err": 0.04, "blink_accuracy": 0.98,
              "squint_err": 0.08, "wide_err": 0.03, "brow_up_err": null, "brow_down_err": null},
  "validation": {"kind": "session", "sessions": ["2026-12-12_08-02-19"]},
  "heldout": {"fixation_err_deg": 1.9, "pursuit_err_deg": 2.0,
              "fixation_err_by_eccentricity": {"0-10": 1.2, "10-20": 1.7, "20-25": 1.9, "25+": 2.3},
              "yaw_err_deg": 1.1, "pitch_err_deg": 1.2,
              "wink_open_eye": 0.97, "wink_onset_open_eye": 0.93, "squint_openness": 0.62, "squint_read_closed": 0.0},
  "guard": {"metric": "gaze_err_deg", "new": 2.1, "previous": 2.4, "previous_compared": true, "replaced": true},
  "sessions": ["2026-12-12_05-55-20", "2026-12-12_08-02-19", "2026-12-12_08-27-31"],
  "extra_sessions": ["2026-12-11_23-22-45"],
  "train_images": 81234, "val_images": 19422, "epoch": 61, "best_epoch": 31,
  "phase_scores": {"grid": 0.9, "squint": 1.4},
  "weak_phases": ["squint", "wink_right"]
}
```

Keys that every reader may rely on:
- **Kept from v2 with the same meaning:** `version`, `input_size`, `gaze_scale_deg`, `right_eye_mirrored`, `exported`, `metrics` (same keys), `sessions`, `train_images`, `val_images`, `epoch`, `phase_scores`, `weak_phases`. EyeModel's worse-model guard and `TrainProgress.FromModelMeta` work unchanged.
- **`format`, `trainer`:** identify v3.
- **`crop`:** per eye, `[x0, y0, x1, y1]` normalised to the raw camera frame of that eye (not mirrored). 0 is the left or top edge, 1 the right or bottom edge.
- **`crop_frame`, `crop_px`:** the camera frame size the model was trained on, and the same rectangle in its pixels as `[x, y, w, h]`.
- **`resize`, `normalise`:** always `"area"` and `"per_image_std4"` in v3. A reader that meets another value refuses the model.
- **`input.channels`:** always `["image", "eye_id"]` in v3.

What the metrics mean in v3:
- **They are held out** (from recordings the model was not trained on):
  - with 2+ complete recordings, the newest complete the app recording is held out (`validation.kind: "session"`);
  - otherwise whole prompts are held out (`"steps"`): of a kind of prompt (phase) recorded 3 or more times its 3rd, 8th, 13th... (so every such expression, wide included, is tested on prompts the model has not seen); of a rarer kind, `step_index % 5 == 2`.
- **The final model is then retrained on all recordings** for the best number of rounds. So the numbers describe a model trained on less data, which is conservative.
- **`metrics.gaze_err_deg`:** the mean angular error over the held-out gaze prompts that show the iris: grid, grid_check, pursuit, look up, look down. Squint, wide and eyelid prompts are left out of this number (the gaze while squinting is reported on its own: `heldout.squint_gaze_err_deg` and `squint_gaze_hard_err_deg`, §7).
- **`metrics.blink_accuracy`:** as before: open/closed right on frames labelled below 0.15 or above 0.85.
- **`heldout`:** detail for the UI and report. Optional: readers must not require any key in it.

`guard` is the trainer's own worse-model check. Before replacing `model.onnx`, the trainer scores the existing model (v2 or v3, each with its own preprocessing) on the same held-out data:
- If the new model is worse, it keeps the old files and exits with code 4.
- `previous_compared: false` means the old model had trained on the held-out recording, so the comparison would favour it and was skipped.
- `--fresh` skips the guard.

## 3. Live preprocessing: camera JPEG to tensor (v3)

For each eye, with `S = input_size`:

1. **Decode** the JPEG to 8-bit grey, W×H (unchanged: `EyePreprocess.Decode`). Training uses `cv2.imdecode(IMREAD_GRAYSCALE)`.
2. **Crop rectangle in pixels** for this eye:
   - If `(W, H) == crop_frame`, use `crop_px[eye]` = `(x, y, w, h)`.
   - Otherwise compute it from `crop[eye] = [x0, y0, x1, y1]`:
     - `edge(v, n) = clamp(floor(v * n + 0.5), 0, n)`, in double precision;
     - `x = min(edge(x0, W), W - 1)`, `y = min(edge(y0, H), H - 1)`;
     - `x1p = max(edge(x1, W), x + 1)`, `y1p = max(edge(y1, H), y + 1)`;
     - `w = x1p - x`, `h = y1p - y`.
   - With a slip offset `(dx, dy)` (whole camera px), the rectangle moves by it and is then slid back inside the frame, same
     size: `x = clamp(x + dx, 0, W - w)`, `y = clamp(y + dy, 0, H - h)` (`data.crop_rect`, `EyeInputSpec.CropRect`). No edge
     pixels are repeated.
3. **Crop** the raw (unmirrored) frame: copy rows `y..y+h-1`, columns `x..x+w-1` into a contiguous w×h buffer.
4. **Resize** the w×h buffer to S×S with OpenCV INTER_AREA (`EyePreprocess.ResizeArea(crop, w, h, dst, S, S)`, already exact for downscales). The crop is stretched if it is not square; v3 trainers write square crops.
5. **Mirror** the right eye's columns if `right_eye_mirrored` (`MirrorRows`), after the resize, as in v2.
6. **Tensor:** `EyePreprocess.ToInput` unchanged:
   - channel 0: `(u8 - mean) / max(std, 4)`, numpy float32 semantics;
   - channel 1: the eye id, 0 left, 1 right;
   - both eyes in one batch `[n, 2, S, S]`, left first.
7. **Outputs**, unchanged from v2:
   - `gaze[i] * gaze_scale_deg` gives yaw and pitch in degrees; negate the right eye's yaw (it was mirrored);
   - `gaze_logvar` is the per-axis log variance;
   - `openness`, `squint`, `wide`, `brow_up` and `brow_down` are each 0..1 (sigmoid).

Steps 2–3 are the only new code. v2 is the same pipeline with the crop rectangle `(0, 0, W, H)`, so one code path can serve both.

**Live view heatmap.** An input cell `(u, v)` maps back to the camera frame at `x + (u + 0.5) * w / S`, `y + (v + 0.5) * h / S`. For the right eye, un-mirror first: `u → S - 1 - u`.

**Cost.** The crop is the same size as or smaller than the frame, so it costs no more than v2. The network at S = 112 has the same cost as today's model.

### Test vectors (`%TEMP%\dae-eye-acc\contract\`)

`vectors.json` lists 10 cases:
- 8 recorded JPEGs: grid, wink, squint and closed, left and right, 200×200;
- 2 synthetic grey frames of 321×240, which test the normalised-rectangle rounding (`crop_px` there: left `[0,0,218,163]`, right `[103,0,218,163]`).

Each case has:
- **`jpeg`:** the camera bytes (null for the synthetic frames).
- **`gray`:** the `cv2.imdecode` result, W*H bytes.
- **`crop`, `crop_px`:** the normalised and pixel rectangles.
- **`u8`:** S*S bytes after crop, resize and mirror.
- **`input`:** float32 little-endian `[2, S, S]`.
- **`mean_f32_hex`, `std_f32_hex`:** the float32 bits of the normalisation.

What a C# test should check:
1. Decode the JPEG and compare it with `gray`. GDI+ and libjpeg may differ by ±1; the existing golden tests cover this.
2. From the given `gray`, `u8` must match **exactly**.
3. `input` must match exactly (`ToInput` is already bit-exact with numpy).

## 4. ONNX graph

Same as v2:
- **Input:** `input` float32 `[n, 2, S, S]`.
- **Outputs, in this order:** `gaze` `[n,2]`, `gaze_logvar` `[n,2]`, `openness` `[n,1]`, `squint` `[n,1]`, `wide` `[n,1]`, `brow_up` `[n,1]`, `brow_down` `[n,1]`; a v3.1 model adds `pupil` `[n,3]` as the eighth (§8); a v3.2 model adds `iris` `[n,4]` and/or `lid_curve` `[n,10]` after it (§9). Find the optional ones by name.
- **Shape:** dynamic batch axis `n`, opset 17.
- **Batching:** batch 1 and 2 must both work, and so must 1 to 64 for the heatmap probe.

## 5. Trainer command line

Run from the tools folder (the one holding `dae_eye\`), as EyeTrainer does today. dae_eye imports nothing from the original's `eyetrack` package:

```
python -u -m dae_eye.train --data <type folder>\sessions --out <type folder> --ipd <mm>
       [--extra-data <folder>]...   more recordings to learn from (e.g. the original app's data\sessions); never held out
       [--epochs N]                 most rounds for the held-out pass (default 40; early stop)
       [--size 112]                 network input size
       [--crop auto|default|full]   eye crop: from the data (default), the fixed default rectangle, or the whole frame
                                    (full: crop [0,0,1,1], crop_px [0,0,W,H])
       [--crop-rect "x0,y0,x1,y1;x0,y0,x1,y1"]   the user's crop (config.json model.crop), left;right, normalised to the
                                    camera frame: each inside 0..1 and at least 0.3 of the frame each way; overrides --crop.
                                    A crop that isn't square is stretched to the square input.
       [--seed 0] [--cpu] [--fresh] [--gentle]
       [--pupil auto|off]           pupil head (§8): trained when the recordings hold enough pupil marks (default), or never
       [--iris auto|off] [--lids auto|off]   iris and lid heads (§9): trained when there are enough labels (default), or never
       [--auto-labels on|off]       read labels_auto.json, the app's eye-finder labels (§9; default on)
       [--play ""]                  accepted and ignored (EyeTrainer's current arguments keep working)
```

`EyeTrainer.Arguments` only needs `-m dae_eye.train` instead of `-m eyetrack.train`.

What it writes into `--out`:
- `model.onnx` and `model_meta.json`, atomically (tmp file, then replace);
- `train_status.json`;
- `dae_checkpoint.pt`, its own checkpoint. It never reads or writes the original's `checkpoint.pt` or `checkpoint_last.pt`.

It never writes into the sessions folders. It watches `<out>\stop_training` between rounds, as train.py does.

### Exit codes

| code | meaning | last line |
|---|---|---|
| 0 | new model saved | `Training finished.` |
| 1 | not enough data | `Not enough recorded data to train. Record a session first.` |
| 2 | bad arguments, or PyTorch, OpenCV or ONNX missing | the error |
| 3 | stopped (stop_training) before a model was saved | `Stop requested.` |
| 4 | trained, but the current model scored better on the same held-out data: kept it | `Kept the current model: ...` then `Training finished.` |

If the run is stopped after a model was saved, the exit code is 0.

### Progress lines

These keep the format `TrainProgress.Parse` reads:
- `Training on <GPU name>`, or `Training on the CPU (slow). ...`
- `Loaded <N> new images. Training set: ... Validation: <M> images (session <name>)`
- `Round <i>/<n> (<s>s): gaze error <x.xx>° (90% under <y.y>°), blink <z>% right, eyelid error ..., squint ..., wide ...`
  - The metrics are held out.
  - There are two passes: the held-out pass with early stop, then the final pass on all data. The counter runs across both, and `n` is revised once the early stop knows the final pass's length.
  - During the final pass, the line repeats the held-out metrics of the chosen round.
- `Saved model.onnx (live tracking picks it up automatically).`
- `Kept the current model: the new one is not better on the held-out recording (<new>° vs <old>°).`
- `Continuing from the last trained model.`: never printed. v3 always trains fresh, which takes minutes on a GPU. `dae_checkpoint.pt` holds the final weights for reference only.
- `Stop requested.`, `Training finished.`
- New informational lines that the parser ignores: `Eye crop: left [...], right [...] (auto).`, `Held-out pass: ...`, `Final pass on all recordings: ...`, `Stopping early: ...`, `Pupil marks: <n> marks label <m> frames with a visible pupil and <k> without (<d> left out: the eye moved or blinked). [Training the pupil head.]`.

### `train_status.json`

Same keys as today:

```json
{"time": <unix s>, "state": "loading|training|done|waiting|stopped", "epoch": i, "total_epochs": n, "metrics": {...}, "message": "..."}
```

plus `"pass": "heldout" | "final"`, which readers may ignore.

## 6. Self-test (toolchain check)

```
python -u -m dae_eye.selftest
```

What it does:
- makes two small synthetic recordings in a temp folder (no camera or stream needed);
- trains 2 rounds;
- exports;
- loads the ONNX in onnxruntime, checks it against PyTorch on batch 1 and 2, and times it.

It prints the same lines EyeToolchain parses today:
- `torch <ver>, CUDA available: <True|False> (<gpu>)`
- `trained 2 rounds in <s>s`
- `live model speed: <ms> ms per frame pair`
- `PASS`, or `FAIL: <why>`

It exits 0 on PASS and 1 on FAIL. In `EyeToolchain.VerifyAsync`, `-m eyetrack.selftest_train` becomes `-m dae_eye.selftest`.

Since v3.1 the self-test also writes pupil marks into its synthetic recordings and checks that:
- they are spread to the prompts' frames at the drawn pupil (within 1 px);
- they land on the pupil in the network input (within 1.5 px);
- the training augmentation moves the labels with the image;
- the trained model has the `pupil` output and the v3.1 meta;
- a model without the head still exports the seven v3 outputs.

## 7. Labels the v3 trainer adds (for the protocol and UI teams)

- **Squint prompts** get openness `1 - 0.4 * squint`, which is 0.6 at a full squint. This equals `EyeCalibration.SquintFloorMin` and stays above the 0.35 blink threshold, so a squint is never learnt as a closed eye.
- **Squint gaze** counts: a `squint` or `slow_squint` row is labelled with the dot's place as its gaze, whatever the recording's `gaze_valid` says (recordings before 2026-12-21 state 0 there; `dae_eye.data.SQUINT_GAZE_PHASES`, option `squint_target_gaze`, on by default). New recordings state it valid and hold squints at 13 places and two following a moving dot. The held-out detail has `squint_gaze_err_deg` (all squint frames), `squint_gaze_hard_err_deg` (those where the model's own squint output is over 0.65) and `squint_gaze_frames`; the live app reads `squint_gaze_hard_err_deg` from `model_meta.json` (`EyeSquintGaze.Floor`) to decide how far its squint hold is still needed.
- **Wink prompts:** the eye that stays open is labelled 1 from 1.5 s into the prompt. The settle window is included, so the moment the other eye shuts is learnt as "open eye stays open".
- **Recordings from the original app** (`--extra-data`) are training data only.

## 8. v3.1: the pupil output (optional)

Binding. A v3.1 model is a v3 model with one more output; everything in §1–§7 holds unchanged.

### Meta
- `"version"` stays **3**. A v3.1 model is recognised by `"pupil_output": true`, and `"outputs"` then also lists `"pupil": [3]`.
- Plain models have `"pupil_output": false` (or no key, from older trainers). They work as before.
- **Optional, readers must not require them:**
  - `"pupil_marks": {"marks", "frames", "visible", "dropped"}`: how many marks were used, how many frames they labelled (with a visible pupil, and how many were left out);
  - in `"heldout"`: `pupil_frames`, `pupil_err_px` and `pupil_err_px_p90` (camera pixels), and `pupil_visible_accuracy` when the held-out data has pupil labels;
  - also in `"heldout"`: `gate_drop_gaze` and `gate_drop_hidden` (shares of held-out gaze frames, and of frames with no visible pupil, whose mean `gaze_logvar` is above −2.5, the live gate), and `logvar_gaze` and `logvar_hidden`.

### ONNX
- **The output** `pupil` float32 `[n,3]` comes **eighth**, after `brow_down`. The first seven outputs are unchanged in name, order, shape and meaning.
- **Readers** find it by name (`"pupil"`). A the app that reads only the first seven ignores it.

### Meaning of `pupil[i] = (u, v, logit)`
- **`u`, `v`:** the pupil centre in the network input **as the network sees it** (the right eye mirrored), continuous:
  - 0 is the left or top edge of the S×S input and 1 the right or bottom edge;
  - pixel `i`'s centre is `(i + 0.5) / S`.
  - The head is an unconstrained linear output, so values slightly outside 0..1 occur near the crop edge. Clamp them only for display.
- **`visible = sigmoid(logit)`:** how sure the model is that the pupil is visible. Show the pupil at 0.5 or more.

### To camera pixels (display)
1. **Unmirror:** for the right eye, if `right_eye_mirrored`, `u → 1 − u`.
2. **The crop rectangle** `(x, y, w, h)` for this eye and frame size, exactly as in §3 step 2 (`crop_px` when the frame size equals `crop_frame`, otherwise the rounding rule).
3. **Map:** `X = x + u·w` and `Y = y + v·h`, in continuous pixels of the unmirrored camera frame (pixel `(i, j)`'s centre is `(i + 0.5, j + 0.5)`).

The inverse, for marks going into training: `u = (X − x) / w` and `v = (Y − y) / h`, then mirror `u` for the right eye. A mark outside the crop gets no pupil label: the network can't see it.

**Test vectors:** `%TEMP%\dae-eye-acc\contract31\pupil_vectors.json` (generator `make_vectors31.py`). It has 24 cases: 200×200 (the `crop_px` path) and 321×240 (the rounding path), left and right, including u and v at 0, at 1 and slightly outside. Each case gives:
- `eye`, `frame`, `crop_px_used`;
- `output` `[u, v, logit]`;
- the expected `camera` `[X, Y]` and `visible`.

### Manual labels: `labels_manual.json`
**the app's marking tool** writes it into the recording's folder, atomically. It is the only file the app writes there. The trainer only reads it.

```json
{ "version": 1, "frames": [
  { "frame_id": 123, "eye": "left", "step_index": 12,
    "state": "visible" | "closed" | "not_visible",
    "pupil": [x, y], "iris_r": 18.5,
    "iris_points": [[x, y], ...], "iris": {"cx": x, "cy": y, "rx": r, "ry": r, "angle_deg": a},
    "eye_outline": [[x, y], ...],
    "by": "user", "time": "2026-12-12T12:00:00Z" } ] }
```

- **`pupil`:** continuous pixels of the full original (unmirrored) camera frame, in the convention above. It is never in crop or model-input coordinates, and it is null unless `state` is `"visible"`. A `"visible"` entry with a null `pupil` (only shapes marked so far) is not a pupil mark; its shapes still count (§9).
- **`iris_r`:** optional, in pixels: `(rx + ry) / 2` of `iris` when there is one. When present, it sizes the patch the trainer matches (1.2 × `iris_r`, 8–30 px).
- **Shapes:** the full spec is in `local://labels-manual-shapes.md`. All coordinates are camera pixels, the same as `pupil`; every key may be null or absent.
  - `iris_points`: the clicked points on the visible iris edge.
  - `iris`: the ellipse (or circle) fitted through them, whole, including behind a lid. `rx` lies along `angle_deg` (from +x towards +y), `ry` perpendicular. In the model input, map the centre like `pupil`, scale the radii by the crop scale, and negate `angle_deg` for the mirrored right eye.
  - `eye_outline`: a closed polygon of the eye opening, along one lid and back along the other.
  - `eye_outline_open`: The app's half-drawn outline. Not a label: ignore it.
  - `lid_top`, `lid_bottom`: older files only; new marks don't write them (the key is absent).
- **The trainer reads** `frame_id`, `eye`, `state`, `pupil`, `iris_r`, and since v3.2 `iris` and `eye_outline` (§9). It ignores every other key.
- **A frame is keyed by `(frame_id, eye)`.** A later entry replaces an earlier one. Entries with another `version`, an unknown `state` or an unreadable `pupil` are skipped.

### How the trainer uses the marks (`data.Session.pupil_targets`)
- **Every mark labels its own frame,** settle time included.
- **Fixation prompts** (`grid`, `grid_check`, `grid_edge`, `look_up_open`, `look_down_open`): a visible mark labels the same eye's frames of the same prompt, after the settle and within 3 s of it (`PROPAGATE_S`), using the nearest mark in time.
- **Pursuit:** the frames between two visible marks at most 1 s apart (`PURSUIT_GAP_S`) get the position interpolated in time.
- **Each spread frame's pupil is found again** by matching the marked frame's eye patch near that position (normalised correlation, sub-pixel). The frame is left out when:
  - the patch moved more than 3 px from it (`MOVE_PX`): a saccade;
  - the patch matches below 0.6 (`MATCH_MIN`): a blink or the lid.
- **`closed` and `not_visible` marks** label only their frame.
- **Shut prompts:** every frame after the settle of a prompt that labels the eye's openness 0.1 or less counts as "no visible pupil" anyway.
- **The pupil head is trained** when the training data holds at least 100 frames with a visible pupil (`PUPIL_MIN`), unless `--pupil off`.
- **Without marks there is no head:** the trainer, the network and the outputs are exactly v3.
- **Loss:** on labelled frames only:
  - the position: smooth L1 in input units, weight 10 × `pupil_w` (`pupil_w` 1.0, chosen on held-out runs; 0.3 gave the same gaze and a larger pupil error);
  - visibility: BCE, weight `pupil_vis`, 0.3.
  - No coupling between the pupil and `gaze_logvar` (tried: it puts every shut frame above the live gate, which the openness already does, and it cost pupil accuracy).
  - The augmentation's shift, turn and scale move the position labels with the image.
  - The held-out round is still picked on gaze and eyelids.

## 9. v3.2: iris and lid outputs (optional), the eye-finder labels, the slip_push phase

Binding. A v3.2 model is a v3 model with one or two more outputs; everything in §1–§8 holds unchanged.

### Meta and ONNX
- **`"version": 3.2`** when the model has `iris` or `lid_curve`; then `"iris_output"` / `"lid_output"` say which (both keys are always written, `false` when absent), `"outputs"` lists `"iris": [4]` / `"lid_curve": [10]`, and with the lid head `"lid_u": [0.2, 0.35, 0.5, 0.65, 0.8]`. A pupil-only model stays `"version": 3` with `"pupil_output": true` (v3.1).
- **Order:** the seven v3 outputs, then `pupil` (if any), `iris` (if any), `lid_curve` (if any). Readers find them by name.
- **`iris[i] = (u, v, r, logit)`:** the iris centre in the network input like `pupil` (right eye mirrored), `r` the mean radius as a fraction of the input width, `sigmoid(logit)` how sure it is that the iris is visible. To camera pixels: the centre as `pupil` (§8), `R = r · w` (w the crop's width in camera px).
- **`lid_curve[i]`:** `v` of the upper lid at `u` = 0.2, 0.35, 0.5, 0.65, 0.8, then of the lower lid at the same `u`'s, in the network input (after the mirror). For the right eye, unmirror `u → 1 − u` (the displayed order reverses). Values can fall slightly outside 0..1 (a lid above or below the crop).
- **Optional, in `"heldout"`:** `slip_err_deg` and `slip_frames` (gaze error on `slip_push` frames), `iris_frames`, `iris_err_px` (+ `_p90`), `iris_r_err_px`, `iris_visible_accuracy`, `lid_frames`, `lid_err_px`, `lid_upper_err_px`, `lid_lower_err_px`, `wink_tilt_open_eye`, `wink_tilt_shut_eye`. **In the meta:** `"shape_labels": {"pupil_auto", "iris_manual", "iris_auto", "lid_manual", "lid_auto"}` (labelled frames by source).
- **Log lines** the parser ignores: `Iris and lid labels: ... [Training the iris and lid heads.]` and, after the held-out pass, `Held-out detail: fixation <x>°, pursuit <y>°, headset pushed <z>°, pupil <a> px, iris <b> px, lids <c> px.`

### Labels
- **`labels_manual.json`:** `iris` (the ellipse) gives the centre `(cx, cy)` and the radius `(rx + ry) / 2`; `eye_outline` (closed polygon) is split at its leftmost and rightmost points into two lids, the one higher in the picture being the upper. Both label their own frame only (no spreading), weight 1. A `"closed"` entry labels the iris not visible.
- **`labels_auto.json`** (version 2, written by the app's `EyeAutoLabels` before training, see the shared contract): `pupil`, `iris [cx, cy, r]`, `lid_upper`, `lid_lower` each used when its confidence (`pupil_conf`, `iris_conf`, `lid_conf`) is at least 0.5, with weight 0.3 (`--auto-weight`, hidden). A file whose `"frame"` size differs from the decoded frames is ignored. A hand mark on the same frame wins; a step that says the eye is shut (openness ≤ 0.1, or a natural-blink frame that shut) wins over a finder's pupil or iris (not visible).
- **Mapping** (camera px → network input), exactly as the pupil: the crop rectangle moved by the recording's slip offset (§3 step 2), `u = (X − x) / w`, `v = (Y − y) / h`, then `u → 1 − u` for the right eye. An iris centre outside the crop gets no label. A lid polyline is mapped point by point, sorted by `u`, and sampled linearly at 13 `u`'s (0.05 to 0.95 in steps of 0.075, the five output `u`'s among them); `u`'s outside the polyline are unknown.
- **Augmentation** moves the labels with the image: points like the pupil, the radius times the slip's scale, and each lid's 13 samples are moved and sampled again at the same `u`'s.
- **Loss** (labelled frames only, each weighted by its source): iris position and radius smooth L1 ×10 (`iris_w` 1.0) plus visibility BCE (`iris_vis` 0.3); lid curve smooth L1 ×10 (`lid_w` 1.0) on the known samples only.
- **Heads train** when the training data holds at least 100 frames with a visible iris (`IRIS_MIN`) / with a lid curve (`LID_MIN`), unless `--iris off` / `--lids off`. Without them the model is v3.1 or v3.0 exactly as before. Finder pupils also count towards the pupil head's 100 (`PUPIL_MIN`).

### New recording phases
- Appended to `PHASES`: `slip_push`, `wink_left_tilt`, `wink_right_tilt` (ids 26–28; earlier ids unchanged). Their labels are the steps' own: `slip_push` a fixation with the dot's gaze and openness 1; the tilted winks like `wink_left`/`wink_right`.
- **`slip_push`** frames train gaze and are scored in `gaze_err_deg` (a gaze phase) and `slip_err_deg`, but stay out of every per-recording statistic: the slip alignment's open-eye means (`slip.open_rows`), the automatic crop, the natural-blink labels and the screening (`data.STATS_EXCLUDE`, `data.for_stats`).

### Recording round 3 (2026-12-15): more phases, near dots, shut lids
- **Phases** appended (ids 29–35): `smile`, `laugh`, `smile_wink_left`, `smile_wink_right` (eyelid prompts, labels from the steps: smile openness 1 squint 0.5, laugh 0.8/0.8, smiling winks the shut eye 0 without gaze), `grid_bright`, `grid_near` (fixations, in `FIXATION` and the pupil-mark spreading), `saccade` (a frame is labelled only once its dot has held still 0.25 s, `SACCADE_SETTLE_S`, on top of the step's settle).
- **`target_dist_m`** (labels.csv, every row since this round): each eye's gaze label is `eye_direction` with the IPD at that distance, so a near dot is labelled with its vergence. Rows without it use meta.json `geometry.distance_m`.
- **Gaze scoring:** `grid_bright`, `grid_near` and `saccade` are gaze phases (in `gaze_err_deg`). New `"heldout"` keys: `near_err_deg`, `bright_err_deg`, `saccade_err_deg`, `smile_gaze_err_deg`, `smile_openness` / `smile_openness_err` / `smile_read_closed` (the open eyes of smiles and laughs) and `smile_squint_err`; they are in the `Held-out detail:` line.
- **Brows:** `brow_up` / `brow_down` labels train their outputs wherever a row states them (as before; now recorded).
- **Shut lids:** label column 47 `lid_shut` = 1 where the step says the eye is shut (openness ≤ 0.1: closed, closed_tight, the winking eye), at the bottom of a natural blink (`blink_targets` ≤ 0.1) and on a `"closed"` mark. There the lid head's gap (lower minus upper at u = 0.35, 0.5, 0.65, `LID_CENTRE`) is trained to 0 (smooth L1 ×10 `lid_w`); the positions themselves are free.
- **Openness from the lids** (`"heldout"."openness_from_lids"`, with a lid head): per eye the gap over its `open_relaxed` median gap in the held-out data (`left_open_gap_px`, `right_open_gap_px`), clipped to 0..1, against the steps' openness labels, next to the openness output's error: `{"blinks"|"half_closed"|"squint"|"smile"|"all": {"frames", "lid_err", "head_err"}}`. Also `lid_shut_gap_px` (mean predicted gap on shut frames). Log line: `Held-out eyelid error, from the lid curves vs the openness output: blinks <lid> vs <head>, ...`.

### App side (`EyeTrainer`)
Before starting Python, every recording in `sessions\` with `labels.csv` and `meta.json` that is not `EyeAutoLabels.Current` gets `EyeAutoLabels.Write` (progress "Labelling eyes… n%"). Stop cancels it and the trainer never starts (exit 3). A recording that fails to label is reported in the output and skipped; training goes on.

### Recording categories and what training leaves out (2.3.0)
- **Categories** (`EyeCategories`): `gaze_map` (grid, grid_edge, grid_inner), `bright`, `following` (pursuit, saccade), `close` (grid_near), `push` (slip_push), `relaxed` (open_relaxed, closed, closed_tight, half_closed, lid_25, lid_75, look_up_open, look_down_open, blink_natural, slow_blink), `winks` (wink_left/right and the tilted ones), `smile` (smile, laugh, smile_wink_*), `squint` (squint, slow_squint), `wide` (wide, slow_wide), `brows` (brow_up, brow_down, slow_brow). Every category ends with five `grid_check` dots (the centre and the four edge middles of ±20° by ±15°). The full recording is the categories in this order; each can also be recorded on its own.
- **`meta.json`**: each entry of `steps` carries `"category"` (null for the start pause and the done screen); a category recorded on its own also has `"category"` at the top level and `"section"` with the same id. Recordings from before have neither: `EyeRecordings.CategoriesIn` places their steps by phase (the check dots of an older recording belong to no category).
- **`ignored.json`** (in a recording's folder, written by the app's Recordings window and category rows): `{"categories": ["squint"], "steps": [12, 13, 14]}`. The trainer (`dae_eye.data.read_ignored`, applied in `Session._read_rows`) drops every row whose `step_index` is listed, so those steps are not trained on, scored or used for slip or crop; the rest of the recording is. A missing or unreadable file leaves the recording whole. The next training is made to replace the model (`train.fresh`), as after a deletion.
- **`checks.json`** (in the headset type's folder): the check report's results, newest 20 per category; never read by the trainer. Check runs keep no frames.

### The present output: is there an eye in the picture (v3.3, 2.4.0)
- **Why:** the network is only ever shown eyes, so on the headset's gasket, its headband or the room it still draws a pupil and lids and states a confident gaze (seen 2026-12-23: confidence 1.00, open 1.00, wide 0.54 with the headset on a desk). The slip match of the presence detector (`EyePresence`) scores such a view 0.43 to 0.45, the same as the user's closed eyes (0.44 to 0.46), and the iris finder can fire on the gasket, so the detector cannot tell them apart.
- **Recording:** category `empty` ("Headset off", `EyeCategories.Empty`, last in the full recording): steps of kind `noeye`, phase `no_eye` (id 36, appended to `PHASES`): the gasket, the headband, the room, the headset put down, 10 s of each after a settle (the time to take it off), then a pause to put it back on. No check dots. Nothing is labelled but no eye: `dae_eye.data` gives a `no_eye` frame no gaze, openness or expression, **pupil and iris not visible** (the finders' labels for it are ignored, lids included), and leaves it out of every per-recording statistic (`STATS_EXCLUDE`: slip alignment, crop, blink labels, screening). The finders (`EyeAutoLabels`) skip the kind.
- **Output `present` [n,1]:** a logit, only when the training data holds at least `PRESENT_MIN` (100) no-eye frames (`--present off` never): trained with a binary cross entropy against "this frame is not `no_eye`", every other phase (a shut eye too) as 1, a no-eye frame weighing `PRESENT_NEG_W` (5) times. `model_meta.json`: `"version": 3.3`, `"present_output": true`, `outputs.present: [1]`. A model without it is unchanged (version, outputs as before).
- **Held-out detail:** `present_eye` (share of eye frames read as there, logit above 0), `present_none` (share of no-eye frames read as not there), `present_none_frames`.
- **Live (`EyeRaw.HasSeen`, `Seen`; `EyeSeenFilter`):** the sigmoid of the logit per eye. The eye counts as gone once the model has said below 0.5 for 0.5 s in a row and as back after 0.2 s above; a pause in the frames longer than 0.5 s starts the run again, and without the output (or a frame) for more than 0.5 s nothing is known and the eye counts as there. `EyeEngine.PresenceFrame` takes an eye as present only when the presence detector and this both say yes; an absent eye sends no gaze, and with both gone `NobodyThere` is set as before. The live view's text under each eye adds "Eye in the picture 0.98".
- **Checks:** a gaze check counts an eye the app took as not there as a frame without a usable gaze (it used to leave it out). The check of the category (`EyeChecks`, Empty) passes when neither eye is counted as there in 90 % of the frames with the headset off.
