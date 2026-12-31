using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using DreamAirEye.Backend;

// Simulated tests of the app's logic. No hardware is touched: the cameras are fakes, shared memory blocks are made in-process,
// and parsers run on captured or synthetic data. They do not prove behaviour on real devices.
static partial class Program
{
    static int failures, passes;
    static string sandbox;

    static void Check(bool ok, string name)
    {
        if (ok) { passes++; Console.WriteLine("  PASS " + name); }
        else { failures++; Console.WriteLine("  FAIL " + name); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Isolate everything the app writes (logs, ui-state, the eye folders) before Paths is first touched.
        sandbox = Path.Combine(Path.GetTempPath(), "dae-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", sandbox);
        Environment.SetEnvironmentVariable("APPDATA", sandbox); // VRCFaceTracking's CustomLibs: never the user's
        Environment.SetEnvironmentVariable("DAE_LOCALAPPDATA_ROOT", null);
        Environment.SetEnvironmentVariable("DAE_SIMULATE_NO_STEAMVR", "1"); // no prompt may show in a headset that is in use
        return RunAll();
    }

    // Separate method so nothing app-related is touched before LOCALAPPDATA is redirected.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // Hard guard: never let tests write to the user's real data folder (DreamAirEye) or read the app's.
        if (!Paths.Data.StartsWith(sandbox, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("ABORT: app paths are not redirected to the test sandbox (" + Paths.Data + "). Nothing was run.");
            return 2;
        }
        Directory.CreateDirectory(Paths.Data);
        DreamAirEye.Eye.EyeRecordings.RemoveFolder = d => Directory.Delete(d, true); // the sandbox's recordings never go to the user's Recycle Bin

        Run("App logs stay at two bounded files", LogFileStaysBounded);
        Run("Runtime folder keeps only the payload's files", RuntimeKeepsPayloadOnly);
        Run("Headset check: the Dream Air found among USB device IDs, other headsets named plainly", HeadsetCheck);
        Run("Eye VRCFT module, contract A (Local\\DreamAirEye1): the shared test vector, versioning, the vector through a mapping", EyeShmVector);
        Run("Eye VRCFT module: field mapping to VRCFT, NaN and cleared flags not provided, clamping, pupil mm or 2 + 6 × normalised", EyeShmMapping);
        Run("Eye VRCFT module: a ±30° gaze per eye through contract A and the module reaches VRChat as ±30° (VRCFT's atan), unclipped up to 45°", EyeShmGaze30);
        Run("Eye VRCFT module: seqlock reads against a writer at full speed never mix two frames", EyeShmTornReads);
        Run("Eye VRCFT module: absent mapping retried every 500 ms with one log line, stale after 500 ms, not valid, bad header, stuck writer, reopen", EyeShmStaleAndAbsent);
        Run("Eye VRCFT module, contract B (Local\\DreamAirEyeModule1): status block round trip", EyeModuleStatusRoundTrip);
        Run("Eye VRCFT module: another process of the same user opens both blocks (user DACL), as VRCFT's module process does", EyeShmOtherProcess);
        Run("Eye VRCFT module: other eye modules recognised (EyeTrackVR, Dream Air, Baballonia), CustomLibs scan changes nothing", EyeModuleConflicts);
        Run("Eye VRCFT module: Initialize returns at once (VRCFT gives the eyes to the first reply); the module scan runs in the background, logged once", EyeModuleInitializeFast);
        Run("Eye VRCFT module: Make Baballonia mouth only (IsEyeSupported off, other keys and layout kept, .bak, refused while VRCFaceTracking runs, no-op when already off)", EyeBabbleMouthOnly);
        Run("Eye engine post-processing against the original Python: calibration, One Euro, eyelid filter, fusion, squint and wide, AutoLids, fit", EyePostGolden);
        Run("Eye engine outlier gate (design §6): injected glitch frames, jump confirmation, hold, counters", EyeOutlierGate);
        Run("Eye engine, each eye on its own (default): crossing, converging, an eye lost and borrowing, blend back, divergence rule, 0..1 confidence", EyeIndependentGaze);
        Run("Eye engine, each eye on its own: winks never move the open eye, paired blinks, lone dips, squint and wide per eye", EyeIndependentLids);
        Run("Eye engine, each eye on its own: the outlier gate on the golden recorded frames with glitches injected", EyeIndependentGate);
        Run("Eye engine, each eye on its own: the user's recording through the user's model (winks, closed, blinks, squint, wide), fused for comparison", EyeSessionReplay);
        Run("Eye engine gaze direction: yaw and pitch to a head-space direction (x right, y up, -z forward)", EyeGazeDirection);
        Run("Eye engine ETVR OSC: byte for byte as the original, mapping, sink", EyeEtvrOsc);
        Run("Eye engine contract A writer (Local\\DreamAirEye1): shared vector, flags and NaN, DACL, heartbeat, seqlock, running", EyeShmWriter);
        Run("Eye engine loop: fake frames and model, pairing, frame numbers, status, a stopped camera, calibration swap", EyeEngineLoop);
        Run("Eye engine config.json: defaults, the original's keys, unknown keys kept", EyeConfigFile);
        Run("Eye engine: keep gaze aligned (learned after a Recentre, back after a put-on, capped, slow otherwise, saved, in the engine)", EyeAutoAlignFit);
        Run("EyeSlip: the measure, the live reference, the follower and the moved crop against slip.py and prep_eye (synthetic shifts and the user's recordings)", EyeSlipParity);
        Run("EyeSlip: model_meta.json slip_reference (older models, wrong size, broken), EyeModel's moved crops", EyeSlipMeta);
        Run("EyeSlip: in the engine (trained reference, an older model's live one, the switch, Recentre, another camera size), config.json", EyeSlipEngine);
        Run("EyeSlip: the cost of one measure", EyeSlipTiming);
        Run("Eye input: JPEG to grey, INTER_AREA resize, mirror and normalisation against OpenCV and numpy (golden data)", EyeInputPreprocessing);
        Run("Eye input: ONNX Runtime in C# against the Python goldens (tiny models, the user's model), Predict's mapping, DirectML", EyeInputOrt);
        Run("Eye input: model.onnx hot reload, the worse-model guard, a half-written file, background pick-up", EyeInputModelReload);
        Run("Eye model v3 (the model contract): each eye's crop, INTER_AREA, mirror and tensor bit for bit against the contract's test vectors; v2 unchanged", EyeV3Preprocessing);
        Run("Eye model v3: model_meta v2 and v3 told apart; a newer version, another format, resize, crop or channels refused; the worse-model guard's rule", EyeV3Meta);
        Run("Eye model v3 in EyeModel: loads and predicts on each eye's crop; hot reload and the worse-model guard across v2 and v3; a v4 model refused with its reason", EyeV3ModelLoadAndGuard);
        Run("Eye model v3: Model and training says 'Made with an older trainer; train again to use this one.' for a v2 model only", EyeV3ModelOrigin);
        Run("Eye host: per headset type: engine, folder, config, model and calibration follow the type, the old type's files untouched", EyeHostPerTypeSwitch);
        Run("Eye host: a blocked camera named, outputs saved and the engine restarted on them", EyeHostCameraBlockAndOutputs);
        Run("Eye host: an older camera source and stream addresses are ignored; removed ui-state fields are dropped", EyeHostOldSourceRunsDirect);
        Run("Data folder: an earlier DreamAirEye folder is moved to PimaxEyeTracker with its files, or kept in use when it cannot be moved", DataFolderMove);
        Run("Pimax takeover: the worker's helper messages are recognised; a worker that is not there is reported, no prompt", PimaxTakeoverMessages);
        Run("Eye host: another program has the cameras: the takeover prompt is asked for by itself, once per spell", EyeHostAutoTakeover);
        Run("Eye host: every Pimax type with eye cameras trains its own model and reads its cameras directly by default (XR5 and VR4); a headset with no eye tracker has none", EyeHostHeadsetTypes);
        Run("Eye host: logs start and stop with why, streams, model, first output and a 10 s stall once each", EyeHostLifecycleLog);
        Run("Eye page live gaze: the engine's output plotted (x/-z, y/-z), one eye, not valid, none", GazeViewFeed);
        Run("Eye host: the Dream Air with the EyeChip cameras reads them itself (no SteamVR, game or VRCFaceTracking needed), says why a camera fails", EyeHostDirectCameras);
        Run("EyeChip cameras: the worker's frame pipe (eye, clock, pixels) is read whole from short pipe reads, rejects a bad eye or a cut frame", EyeChipFramePipe);
        Run("Eye recording from raw camera frames: encoded on the writer thread as grayscale JPEG in camera orientation, same gates as JPEG frames, a missing camera reports its own error", EyeCameraRecording);
        Run("Eye host: model folder import, the existing models offered to the Dream Air only", EyeHostModelImport);
        Run("Eye host: VRCFT module install refuses another .NET version, unpacks into CustomLibs\\<ModuleId>, lists other eye modules untouched", EyeHostVrcftInstall);
        Run("Eye host: the VRCFT module's status block read as connected, waiting, conflict, stale", EyeHostModuleStatus);
        Run("Eye recording script: length, dots and outer ring, check dots, winks, labelled squints and ramps, closed and blinks, pauses, short session, top-ups; eye_direction as the data loader", EyeProtocolScript);
        Run("Eye recording: head-locked dots (target_yaw = atan2(x, d), target_pitch = atan2(y, hypot(x, d))), the overlay facing the eyes, meta geometry, the ±25°/±20° grid, the gaze ring", EyeHeadLockedGeometry);
        Run("Eye gaze check wall: crosses to ±30° across and ±20° up and down inside the marker texture, the text above them, the engine's ring on the cross looked at", EyeGazeCheckWall);
        Run("Headset prompts' SteamVR Input: the action set active only while a script is up, given back (no sets) when it ends, when SteamVR closes and when the app closes; never left active (fake SteamVR Input)", ToolInputLifecycle);
        Run("Headset prompts' SteamVR Input: default bindings take only A and B (X and Y) and a wand's trigger and menu button, for continue and stop", ToolInputBindings);
        Run("Eye recording: session folder in the original's format, 60 fps cap, .bin before CSV, cues, early stop, no cameras; read by the data loader (dae_eye.data): step labels as they are, its label rules only for older sessions", EyeSessionFormat);
        Run("Eye recording: pauses wait for the user (start and breaks), an early press skips nothing, meta.json keeps each pause's real length", EyeRecordingPauses);
        Run("Eye training: the trainer (dae_eye.train) on a recording through EyeTrainer (progress, status, v3 model_meta, EyeModel loads it, stop file); GPU only without VR", EyeTrainOnSession);
        Run("Eye training: the trainer's progress lines (recorded output) and train_status.json", EyeTrainProgressParsing);
        Run("Eye quick calibration: five head-locked dots and a close, per-eye affine and eyelid references on synthetic data, cues, one eye missing, cancel", EyeQuickCalibrationFit);
        Run("Eye training tools: verification wording (CUDA, processor, NVIDIA unseen, self-test failed or cut short, no PyTorch), size warning, the check script", EyeToolchainWording);
        Run("Eye training tools: Get training tools verifies with the self-test (dae_eye.selftest) on the stand-in tools; GPU only without VR", EyeToolchainSelfTest);
        Run("Eye host: Record, Stop and Quick calibrate end to end on fake cameras (display reasons, the engine held off, measured IPD, a measuring engine, per type)", EyeTrainingHost);
        Run("Eye live view: snapshots only while a viewer is open, at most 30 a second, the model input and outputs of the same frame", EyeLiveTapHook);
        Run("Eye live view: with no model the cameras still show (whole-frame input, no model output, says so), only while a viewer is open", EyeLiveNoModel);
        Run("Eye live view: values from the engine's outputs (bars, gaze points, combined gaze, gate events, rates, XR4 lids)", EyeLiveViewModel);
        Run("Eye live view: render with fake data (Dream Air, camera images, XR4), says why without an engine, lets go when hidden", EyeLiveViewRender);
        Run("Eye brows: Send eyebrows saved in config.json live.brow_gain (1 on, 0 off) with the other keys kept, read back on the next start; the row shows the model's eyebrow error on its test recording, or says to record and train", EyeBrowSwitch);
        Run("Eye brows: Send eyebrows applied to the running engine at once: contract A carries brows only while on, no restart, the brow filter not reset", EyeBrowLive);
        Run("Eye brows: the live view's Brow up and Brow down bars read the model's calibrated brows, dimmed with a note while Send eyebrows is off (also from the host over a running engine)", EyeBrowLiveView);
        Run("Eye live view overlays: arrow and lid geometry, the pupil search against pupil.py on the user's frames", EyeOverlayGeometryAndPupil);
        Run("Eye live view overlays: the pupil's confidence (round, dark against the iris, clear of lashes and glints) on synthetic and the user's frames; no circle and the arrow from the eye centre on a lashes-and-glint frame", EyePupilConfidence);
        Run("Eye live view overlays: occlusion heatmap, its worker only while shown, at most 3 a second, rebuilt on a model reload; the switch saved", EyeOverlayHeatmapWorker);
        Run("Eye live view overlays: render with the overlays on (the user's frame and model when present), the right eye unmirrored, heatmap cost", EyeOverlayRender);
        Run("Eye live view overlays: the model's own pupil (contract v3.1) as a cross, \"pupil (model)\", beside the image finder's circle; the heatmap off by default", EyeOverlayModelPupil);
        Run("Pupil marking: labels_manual.json round trip (with the iris and eye outline shapes), an old file with lid points, unknown keys kept, the atomic write under a reader, a failed save keeps the old file", PupilLabelsFile);
        Run("Pupil marking: the iris fit (a circle from 3 points, an ellipse from 5) recovers an iris from a 120° arc; degenerate points rejected; inside the eye outline", PupilIrisFit);
        Run("Pupil marking: the frame picker (one per fixation prompt and eye after the settle, a pursuit every 0.5 s, a few per wink and closed prompt) on synthetic and the user's recording", PupilFramePicker);
        Run("Pupil marking: Hardest first with a fake model (no eye first, log variance and error against the dot), cancelled", PupilHardestFirst);
        Run("Pupil marking: the v3.1 pupil output to camera pixels (the contract's vectors, both eyes, the right eye's mirror undone; a tiny ONNX model with the output; v3 without it)", PupilModelOutput);
        Run("Pupil marking: the window (newest recording, hints, clicks and drags in camera pixels across zoom and pan, keys, the Pupil, Iris and Lids tools, Backspace, Delete, K, Hardest first, reopening, other files untouched, Done, renders, 520 px)", PupilMarkerWindowChecks);
        Run("Eye sections: calibration.json's section keys (unknown keys kept), the three-point openness curve, squint and wide from their neutral, the squint floor, the recentre offset, a quick calibration keeping the sections", EyeSectionsCalibrationFile);
        Run("Eye sections: the wink guard (a right wink no longer shuts the left eye; blinks, a blink during a wink and slow blinks still shut both)", EyeSectionsWinkGuard);
        Run("Eye sections: Eyes open and closed, Winks, Blinks, Squint and wide measured on synthetic sections, and refused on bad ones", EyeSectionsMeasure);
        Run("Eye sections: In-between eyelids (holds at three-quarters, half and a quarter with the eyelid picture, the guided slow blink's tone, the five-point openness curve, the picture rendered)", EyeSectionsLidLevels);
        Run("Eye sections: after training, the calibration redone on the new model from the sections' saved recordings (newest complete one, neutral from the relaxed hold, unsaved ones named)", EyeSectionsRedo);
        Run("Eye sections: the script (pause, dot, voice, beeps), the engine's raw output per step, kept for training as a labelled session", EyeSectionsScript);
        Run("Eye sections: Recentre gaze and Set wide neutral (the offset per eye, too few frames, the neutral mapping, saved, applied live to a running engine)", EyeSectionsQuickMeasures);
        Run("Eye sections: the wink fix on the user's recording (Winks and Blinks simulated from it; the open eye's lowest openness before and after; blinks still paired)", EyeSectionsUserWinks);
        Run("Eye sections: Delete model and recordings (only the type's known files, settings and other types kept, refused while training, a running recording stopped first, logged)", EyeSectionsReset);
        Run("Eye sections: Recordings > Manage (the list, incomplete ones marked and left out, delete chosen ones, the next training replaces the model)", EyeRecordingsManage);
        Run("Eye recording script: headset pushes (slip_push: three dots × left/right/up/down, the dot's gaze, open eyes) and tilted winks (labels, after the plain winks), short session, top-ups", EyeProtocolSlipAndTiltWinks);
        Run("Eye recording script: smiles and laugh (labels), bright dots (background 0.8, adapt, pauses), close dots (0.5 m), jumping dot, eyebrow prompts by default, top-up; a recording's target_dist_m column and meta.json dist_m", EyeProtocolFacesLightDepth);
        Run("Eye crop: config.json model.crop (automatic, whole frame, your own rectangles; bad values stay automatic, unknown keys kept)", EyeCropConfig);
        Run("Eye crop: the trainer's crop flag (--crop auto|full, --crop-rect left;right)", EyeCropTrainerFlag);
        Run("Eye crop: a whole-frame model's crop never moves with a slip and never repeats edge pixels", EyeCropWholeFrameModel);
        Run("Eye presence: the user's hardest on-head frames count as an eye, empty views as nobody", EyePresenceScores);
        Run("Eye presence: absent only after the 1 s hold, back after 0.3 s, missing frames not counted, no reference = present", EyePresenceHold);
        Run("Eye presence: in the engine (nobody there: no gaze, both eyes absent in contract A, still running; eyes shut and stale frames stay present)", EyePresenceEngine);
        Run("Eye presence: the put-on realign (from 5 s of open eyes, capped)", EyePresenceAutoAlign);
        Run("Eye presence: the slip follower at 0 px and its reacquire after a put-on", EyePresenceSlipReacquire);
        Run("Eye presence: Recentre's countdown", EyePresenceRecentreCountdown);
        Run("Eye presence: someone else's eyes (open: the pupil and iris finders keep them present; closed: absent only after the long hold, back on opening)", EyePresenceGuest);
        Run("Eye lid finder: synthetic lids within 1.5 px, a closed eye's gap, tracked lids vs the openness estimate, slip line", EyeLidFinder);
        Run("Eye model v3.2: iris and lid outputs, the right eye unmirrored with its lid points reversed", EyeModelV32Outputs);
        Run("Eye lids: a blink reopens from the reading as it rises, the same for either eye; fused mode unchanged", EyeLidReopen);
        Run("Eye lids: a wink holds through a tilt's drift and a strong squint, opens when the eye clearly opens or both eyes squint", EyeLidWinkHold);
        Run("Eye lids: manual eyelid points on, off and on again, reset, linked, calibration.json", EyeLidManualPoints);
        Run("Eye lids: the eyelid response view saves its switches, moves and Reset in calibration.json, the rest kept", EyeLidRangesView);
        Run("Eye lids: manual eyelid points handed to a running engine: the output follows them, the gaze filter and AutoLids' learned state untouched", EyeLidManualLive);
        Run("Eye finders: pupil through glints, large and side-on pupils, the iris from the pupil and on its own, closed eyes and the image edge, labels_auto.json", EyeFinders);
        Run("Eye wink: the open eye of a wink is not sent as wide (gate on), back when the wink ends, an absent eye is no wink, the original's mode unchanged", EyeWinkNotWide);
        Run("Eye overlay: the model's lids and iris stand in where the image finders drop out", EyeOverlayModelFallback);
        Run("Eye prompts: the countdown (ticks and the number to the next beep)", EyeCountdownPrompts);
        Run("Eye audio: a tone has no click", EyeAudioTone);
        Run("Eye audio: cues that meet add up", EyeAudioCuesMeet);
        Run("Eye audio: the same cue asked twice plays once", EyeAudioSameCueTwice);
        Run("Eye audio: the slow blink's tone is held and glides", EyeAudioGuideTone);
        Run("Eye audio: the voice is Hazel, else a female voice", EyeAudioVoiceChoice);
        Run("Eye audio: the voice drops under a beep", EyeAudioBeepOverVoice);
        Run("Eye audio: a new voice line fades the old one", EyeAudioVoice);
        Run("Eye audio: a voice file becomes samples", EyeAudioPrepare);
        Run("Eye audio: the output stream keeps its pace", EyeAudioOutput);
        Run("Eye audio: Windows voice makes a line", EyeAudioSpeechRender);
        Run("Eye audio: every spoken line fits the time before its beep", EyeAudioLinesFit);
        Run("Eye prompts: the dot between the steps", EyeDotBetweenSteps);
        Run("Eye prompts: the get-ready countdown starts when the spoken instructions are over", EyeVoiceHoldsCountdown);
        Run("Eye squint gaze: the trust curve and the hold", EyeSquintGazeUnit);
        Run("Eye squint gaze: the post-processing holds the gaze through a hard squint (both modes)", EyeSquintGazePost);
        Run("Eye squint gaze: on the user's recording the slow squints keep their gaze", EyeSquintGazeUserRecording);
        Run("Eye dilation: the pupil-to-iris ratio on synthetic eyes (grows with the pupil, not with the picture size, none when closed), the mm and 0..1 mapping, the open and squint gates", EyeDilationSynthetic);
        Run("Eye dilation: the filter (median, smoothing, 3 s stale, reset)", EyeDilationFilterBehaviour);
        Run("Eye dilation: the worker thread (each eye its own, a squinting eye takes the other's, an absent eye is forgotten)", EyeDilationTrackerBehaviour);
        Run("Eye dilation: the engine's output follows the pupil and is empty with Send pupil size off; the shared-memory block carries it", EyeDilationEngine);
        Run("Eye dilation: on the user's recording the pupils are smaller on the bright screen than on the dark dots; closed eyes and a 75 % lid are not measured", EyeDilationUserRecording);
        Run("Eye categories: every prompt in one category, check dots ending each, the full recording as all of them, one on its own, the short test", EyeCategoriesScript);
        Run("Eye categories: leaving a category of a recording out of training (ignored.json), the newest good recording used instead", EyeCategoryIgnore);
        Run("Eye categories: the rows (last recorded, leave out, use again), the Recordings window ticks, refused while training", EyeCategoryRowsAndWindow);
        Run("Eye checks: pass or fail per category on the engine's output (dots, squint, wide, eyebrows, winks, eyelids), no verdict on too few frames", EyeChecksEvaluate);
        Run("Eye checks: a check run through the section, nothing kept, a script for each category and for all", EyeChecksRun);
        Run("Eye checks: the history (checks.json), the newest per category, better or worse than last time", EyeChecksHistory);
        Run("Eye checks: faults that must fail (offset, mirrored, frozen or lost gaze, brows as wide, both eyes shut, eyes with the headset off) and the limit where it is", EyeChecksFaults);
        Run("Eye present output: the model's own \"is an eye there\" held steady (gone after 0.5 s of no, back after 0.2 s, one frame never flips it)", EyeSeenFilterRuns);
        Run("Eye present output: read from the model's outputs per eye, nothing said without it", EyeSeenOutputs);
        Run("Eye present output: in the engine (the model sees no eye: both eyes absent, no gaze, nobody there; back again; an older model never)", EyeSeenEngine);
        Run("Eye present output: the Headset off check, and eyes counted as not there fail a gaze check", EyeChecksNoEye);
        Run("Eye lid finder: slanted lids among lash strands and a shadow edge, found the same way every time", EyeLidFinderClutter);
        Run("Eye lid finder: the lids found on the user's recording", EyeLidFinderUserRecording);
        Run("Eye runner: pause and resume (mid-prompt, at a break, first and last part, twice), a second back ends, the keys, the status line, no rows of an abandoned attempt", EyeRunnerPause);
        Run("Eye runner: a missed prompt is taken again once, 8 at most, frames offered to the check", EyeRunnerRetake);
        Run("Eye runner: a calibration section drops an abandoned attempt's samples and frames", EyeRunnerSection);
        Run("Eye runner: dae_eye.data reads a recording with discarded steps", EyeRunnerTrainerReads);
        Run("Eye recorder keys: Enter on a focused Stop button continues and never stops, text boxes keep theirs, the break window", EyeReviewKeys);
        Run("Eye recorder back: quick presses never end it, the pause is latched when accepted, it wins over done, a one-part status", EyeReviewBack);
        Run("Eye recorder files: labels.csv held by a reader is replaced when let go; the trainer leaves incomplete recordings' labels.csv unopened", EyeReviewLockedLabels);
        Run("Eye recorder cameras: a category without both eyes is left out, nothing usable is not kept, stopped cameras pause", EyeReviewCameras);
        Run("Eye recorder top-ups by category and the Wide baseline", EyeReviewTopupAndWide);
        Run("Eye prompt check: evidence by attempt", EyeReviewCheckerAttempts);
        Run("Eye recorder shutdown: the script is ended before the overlays go", EyeReviewShutdown);
        Run("Eye recorder training split: a recording's only headset-off prompt stays in training", EyeReviewHeldOut);
        Run("Eye refresh recording: the tried composition, its places, categories, breaks and length", EyeRefreshPrompts);
        Run("Eye refresh recording: needs a full one, and is never taken for one", EyeRefreshBesideFull);
        Run("Eye refresh recording: run to the end, the trainer reads it complete and not full", EyeRefreshRun);
        Run("Eye recalibration: rows by the step's recorded category, by phase only in recordings without categories", EyeReviewRecalibrationRows);
        Run("Eye prompt check, writer and checks: the low wide dot is not judged, coverage is what was written, Check everything says it starts again", EyeReviewWideDotWriterAndCheck);
        Run("Eye recorder shutdown: a Stop during the last step wins, a busy overlays' worker is still ended", EyeReviewFinalStop);
        Run("Eye overlay outline: lid curves and iris ellipse from a mask, when there is none", EyeOutlineGeometry);
        Run("Eye overlay outline: one source for the lids and the iris, the wide reading along the upper lid", EyeOutlineOverlay);
        Run("Eye overlay outline: the embedded network runs", EyeOutlineNetwork);
        Run("Eye overlay outline: the headset off, nothing is drawn on what the camera sees instead of an eye", EyeOutlineHeadsetOff);
        Run("Eye review: a disk that stalls at the end of a recording", EyeReviewStalledDisk);
        Run("Eye prompt check: Done, Missed or Unknown per prompt from the lid outline (eyes shut, open, one eye for a wink)", EyePromptVerdicts);
        Run("Eye prompt check: wide judged against the wearer's own open lids, forgotten on Reset", EyePromptWideAndReset);
        Run("Eye prompt check: a full queue drops frames without blocking the camera threads or Finish", EyePromptQueueFull);
        Run("Eye host: Reconnect stops and starts the engine again, and a declined prompt is asked again", EyeHostReconnect);
        // Last: it makes the WPF Application (Theme.xaml) the page is laid out with.
        Run("Narrow window: the Eye page keeps every control and value whole at the narrowest width, on every tab and with the eye images open", NarrowLayout);
        Run("Eye live view: 3D headset snapshot mapping and saved setting", EyeHeadsetMapping);
        Run("Eye live view: 3D headset poses, layout and update cost", EyeHeadsetRender);
        Run("Eye live view: popped out and closed again, it runs in its new place at once", EyeLiveViewPopOut);

        try { Directory.Delete(sandbox, true); } catch { }
        Console.WriteLine(failures == 0 ? "ALL PASSED (" + passes + ")" : failures + " FAILED, " + passes + " passed");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>APPTESTS_ONLY (a word in the group's name) runs only the matching groups, for a quick check of one area.</summary>
    static readonly string onlyGroups = Environment.GetEnvironmentVariable("APPTESTS_ONLY");

    static void Run(string name, Action test)
    {
        if (!string.IsNullOrEmpty(onlyGroups) && name.IndexOf(onlyGroups, StringComparison.OrdinalIgnoreCase) < 0) return;
        Console.WriteLine(name);
        try { test(); }
        catch (PrivateDataMissing e) { Console.WriteLine("  SKIP " + e.Message); }
        catch (Exception e) { failures++; Console.WriteLine("  FAIL exception: " + e); }
    }

    sealed class PrivateDataMissing : Exception { public PrivateDataMissing(string name) : base(@"needs tests\private\" + name + " (from recordings of real eyes, not published)") { } }

    /// <summary>A file of tests\private: recordings of real eyes and data made from them, kept out of the repository. Without it the test group is skipped.</summary>
    static string PrivateData(string name)
    {
        string path = Path.Combine(RepoRoot(), "tests", "private", name);
        return File.Exists(path) ? path : throw new PrivateDataMissing(name);
    }

    /// <summary>Runs the dispatcher (timers included) for ms milliseconds.</summary>
    static void PumpFor(int ms)
    {
        var frame = new DispatcherFrame();
        var stop = new DispatcherTimer(TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background, (s, e) => { ((DispatcherTimer)s).Stop(); frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>A new folder in the sandbox for one test.</summary>
    static string TempFolder(string tag) { string d = Path.Combine(sandbox, tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 6)); Directory.CreateDirectory(d); return d; }

    /// <summary>A file of this repository, found from the test's folder upwards.</summary>
    static string FindUp(string relative)
    {
        for (var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, relative))) return Path.Combine(d.FullName, relative);
        throw new FileNotFoundException(relative);
    }

    // The app's log: past the limit it becomes app.previous.log and a new one starts, so it never takes more than two files.
    static void LogFileStaysBounded()
    {
        string dir = Path.Combine(sandbox, "log-rotation"), log = Path.Combine(dir, "app.log");
        Directory.CreateDirectory(dir);
        const long max = 64 * 1024;
        string line = new string('x', 200);
        for (int i = 0; i < 20000; i++) LogFile.Append(log, i + " " + line, max);
        var files = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(f => f).ToArray();
        Check(files.SequenceEqual(new[] { "app.log", "app.previous.log" }), "4 MB of lines leave two files, the log and app.previous.log (" + string.Join(", ", files) + ")");
        Check(files.All(f => new FileInfo(Path.Combine(dir, f)).Length < max + 300), "each stays within the limit plus one line");
        Check(File.ReadLines(log).Last().Contains(" 19999 "), "the newest line is in the current log");
    }

    // The runtime folder holds only the current payload: files an earlier build extracted and this one no longer has go.
    static void RuntimeKeepsPayloadOnly()
    {
        string root = Path.Combine(sandbox, "runtime-fixture");
        string[] payload = { @"eye\tools\dae_eye\train.py", @"eye\vrcft\DreamAirEye-VRCFT.zip", "README.txt" };
        string[] stale = { @"eye\tools\dae_eye\old.py", @"eye\gone\file.bin", @"eye\vrcft\DreamAirEye-VRCFT.zip.new", "OLD.txt" };
        foreach (var f in payload.Concat(stale)) { string p = Path.Combine(root, f); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, f); }
        Payload.RemoveStale(root, new HashSet<string>(payload.Select(f => Path.GetFullPath(Path.Combine(root, f)).ToUpperInvariant()), StringComparer.OrdinalIgnoreCase));
        var left = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => f.Substring(root.Length + 1)).OrderBy(f => f).ToArray();
        Check(left.SequenceEqual(payload.OrderBy(f => f)), "only the payload's files stay, matched ignoring case (" + string.Join(", ", left) + ")");
        Check(!Directory.Exists(Path.Combine(root, @"eye\gone")) && Directory.Exists(Path.Combine(root, @"eye\vrcft")), "folders left empty go; the payload's stay");
    }

    // Pimax headsets are told by USB product ID (34A4) and eye chip (2104: 0561 XR5, 0220 VR4); the Crystal Super's variants share 0040.
    static void HeadsetCheck()
    {
        var dreamAir = HeadsetInfo.Match(new[] { @"USB\VID_046D&PID_C52B\5&1A2B", @"USB\VID_34A4&PID_0043\100000000001", @"USB\VID_34A4&PID_0044\DA1234567", @"USB\VID_2104&PID_0561\XR5DA-DA1234567", @"USB\VID_34A4&PID_0040\CS7654321" });
        Check(dreamAir.Key == "DreamAir" && dreamAir.Product == HeadsetInfo.DreamAirProduct && dreamAir.Serial == "DA1234567" && dreamAir.Chip == EyeChip.XR5
              && HeadsetInfo.Problem(dreamAir) == null && dreamAir.Name == "Pimax Dream Air",
              "a Dream Air (0044, XR5) is found with its serial; the USB-only 0043 does not take its place");
        var se = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0042\SE111", @"USB\VID_2104&PID_0561\XR5SE-SE111" });
        Check(se.Key == "DreamAirSE" && se.Chip == EyeChip.XR5 && HeadsetInfo.Problem(se) == null, "a Dream Air SE (0042, XR5): its own type");
        var oled = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0040\CS1", @"USB\VID_2104&PID_0561\XR5CS-CS1" });
        Check(oled.Key == "CrystalSuperOLED" && oled.Name == "Pimax Crystal Super (8K OLED)" && HeadsetInfo.Problem(oled) == null,
              "a Crystal Super with the XR5 chip is the 8K OLED");
        var qled = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0040\P400A0B000000000001", @"USB\VID_2104&PID_0220\VRD02-P400V0F000000000002" });
        Check(qled.Key == "CrystalSuperQLED" && qled.Chip == EyeChip.VR4 && qled.Serial == "P400A0B000000000001" && HeadsetInfo.Problem(qled) == null,
              "a Crystal Super with the VR4 chip (as a 50 PPD shows up: 0220, serial VRD02-…) is a QLED (50 PPD, 57 PPD, Ultrawide)");
        var bare = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0040\CS3" });
        Check(bare.Key == "CrystalSuper" && !bare.HasEyes && HeadsetInfo.Problem(bare).Contains("eye cameras are not showing up"),
              "a Crystal Super with no eye chip showing: not told apart, and says why: \"" + HeadsetInfo.Problem(bare) + "\"");
        var light = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0018\CL1" });
        Check(light.Key == "CrystalLight" && HeadsetInfo.Problem(light) == "The Pimax Crystal Light has no eye tracker.", "a Crystal Light has no eye tracker: \"" + HeadsetInfo.Problem(light) + "\"");
        var og = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0012\C1", @"USB\VID_2104&PID_0220\VR4-C1" });
        Check(og.Key == "Crystal" && og.HasEyes && og.Chip == EyeChip.VR4, "a Crystal (0012) with the VR4 chip");
        var unknown = HeadsetInfo.Match(new[] { @"USB\VID_2104&PID_0561\XR5ZZ-NEW1" });
        Check(unknown.Key == "PimaxXR5" && unknown.HasEyes && unknown.Product == 0, "a headset the table does not know, with an XR5 chip: still tracked, under its chip's name");
        var otherTobii = HeadsetInfo.Match(new[] { @"USB\VID_2104&PID_0313\TOBII-4C" });
        Check(!otherTobii.Present && HeadsetInfo.Problem(otherTobii) == "No Pimax headset with eye tracking is plugged in.", "another Tobii eye tracker (not a Pimax chip) is no headset");
        var none = HeadsetInfo.Match(new[] { @"USB\VID_34A4&PID_0044\5&2B3C&0&1" });
        Check(!none.Present && HeadsetInfo.Problem(none) == "No Pimax headset with eye tracking is plugged in.", "an ID Windows made up (no serial) is no headset: \"" + HeadsetInfo.Problem(none) + "\"");
        Check(HeadsetInfo.TypeName(EyeModels.DreamAir) == "Dream Air" && HeadsetInfo.TypeName("CrystalSuperQLED") == "Crystal Super (QLED)", "the types' names");
        Check(EyeModels.EngineFor("DreamAir") == EyeEngineKind.Cnn && EyeModels.EngineFor("DreamAirSE") == EyeEngineKind.Cnn && EyeModels.EngineFor("CrystalSuperOLED") == EyeEngineKind.Cnn
              && EyeModels.EngineFor("CrystalSuperQLED") == EyeEngineKind.Cnn && EyeModels.EngineFor("PimaxVR4") == EyeEngineKind.Cnn
              && EyeModels.EngineFor("CrystalLight") == EyeEngineKind.None && EyeModels.EngineFor("CrystalSuper") == EyeEngineKind.None && EyeModels.EngineFor("") == EyeEngineKind.None
              && EyeModels.EngineFor("CrystalSuper50PPD") == EyeEngineKind.Cnn,
              "every headset with eye cameras trains its own model; none for no type, the Light, or a Super whose chip isn't showing");
    }

}
