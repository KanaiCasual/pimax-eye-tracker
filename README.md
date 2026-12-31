# Pimax Eye Tracker

Eye tracking for Pimax headsets. It reads the headset's eye cameras, runs a model trained on your own eyes, and sends the
result to VRChat and other apps through VRCFaceTracking (its own module) and EyeTrackVR OSC. Unofficial: not made by or
affiliated with Pimax.

## Headsets

| Headset | Eye cameras | Status |
|---|---|---|
| Dream Air | XR5 | tested |
| Dream Air SE | XR5 | untested |
| Crystal Super 8K OLED | XR5 | untested |
| Crystal Super QLED (50 PPD, 57 PPD, Ultrawide) | VR4 | 50 PPD: cameras tested; the rest untested |
| Crystal | VR4 | untested |
| Crystal Light | none | no eye tracker |

The app tells the headset from its USB IDs. Each headset type keeps its own model, calibration and recordings.

## Download

Get `PimaxEyeTracker.exe` from the [releases page](../../releases). It is one file, with no installer. You need Windows 10 or 11, a
Pimax headset with eye tracking, and SteamVR for the recording and calibration prompts in the headset. Each release lists the
file's SHA-256 so you can check the download. The builds are betas.

## First start

1. Close anything else that uses the eye cameras (SRanibro, Broken Eye).
2. Start the app and turn on **Run the engine**. If Pimax Play's eye runtime holds the cameras, Windows asks for administrator
   permission once: a small helper keeps that runtime off while the app runs and starts it again when the app closes. If you
   declined, press **Reconnect**.
3. Put the headset on. The infrared lights stay off until you do, so the pictures are almost black before that.
4. On **Record and train**, make a full recording and train your model. The app downloads the training tools with one click.
   Until a model is trained, the live view shows the cameras but nothing is tracked.
5. On **Games and VRChat**, install the VRCFaceTracking module.

The app keeps its data in `%LOCALAPPDATA%\PimaxEyeTracker`: models, calibration, recordings (pictures of your eyes), training
tools and `app.log`. Installing the VRCFaceTracking module writes to VRCFaceTracking's own folder. Nothing is uploaded.

## What is in the source

| Folder | Contents |
|---|---|
| `app` | The Windows app (C#, .NET Framework 4.8): engine, live view, recording, calibration, headset prompts, outputs |
| `tools/dae_eye` | The trainer (Python, PyTorch) |
| `vrcft` | The VRCFaceTracking module |
| `camera-worker` | The camera reader's open part: its main program (`Program.cs`) |
| `tests` | The app's tests |
| `docs` | [The eye model contract](docs/eye-model-contract.md): the model's inputs, outputs and labels |

**One part is not here:** the code that signs in to the headset's eye cameras, and with it the code that stops and restarts
Pimax's eye runtime. The camera reader comes ready-made as
`PimaxEyeCamera.exe`, attached to the release, and the build script downloads it. The rest can be read, changed and built.

## Build

You need Windows, the .NET SDK 10, git, and VRCFaceTracking 6 installed through Steam (or pass its folder with
`-VrcftDir`). The finished app also works with VRCFaceTracking 5.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This builds the VRCFaceTracking module, downloads the camera reader and checks its SHA-256, builds the app, runs the tests, and
writes `dist\PimaxEyeTracker.exe`. `-SkipTests` skips the tests.

The tests that need recordings of real eyes are skipped, because those recordings are not published. The trainer's tests also need
`DAE_EYE_PYTHON` set to a Python with PyTorch, NumPy, OpenCV and ONNX. The trainer's own check, from `tools`:

```powershell
$env:CUDA_VISIBLE_DEVICES = "-1"; python -m dae_eye.selftest
```

## Credits

Thanks to Venti, the original creator of Dream Air Eye Tracking, for the excellent base this work started from, and for allowing
it to be continued. All credits are in [ATTRIBUTION.txt](ATTRIBUTION.txt).

## License

[GPL-3.0](LICENSE). You may use, change and share it; if you share a changed version, share its source under the same license.
`PimaxEyeCamera.exe` is a separate program with its own terms, in [ATTRIBUTION.txt](ATTRIBUTION.txt).
