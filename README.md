# Dream Air Eye Tracker

Eye tracking for the Pimax Dream Air. It reads the headset's eye cameras directly, runs a model trained on your own eyes, and
sends the result to VRChat and other apps through VRCFaceTracking (its own module) and EyeTrackVR OSC.

This repository holds releases only. The software is proprietary and its source is not published.

## Download

Get `DreamAirEyeTracker.exe` from the [latest release](../../releases/latest). It is one file: there is no installer and nothing
else to download. Windows 10 or 11, a Pimax Dream Air, and SteamVR for the recording and calibration prompts in the headset.
Each release lists the file's SHA-256 so you can check the download.

## First start

- **Cameras:** the app reads the eye cameras itself. The first time, it takes the camera connection from your own SRanibro
  0.1.11-beta: start SRanibro once and close it again, or choose its `SRanibro.exe` under Advanced.
- **Model:** record a session in the app and train your model. Until then the app shows the cameras but does not track.
- **VRCFaceTracking:** install the app's module with the button in the app.

Everything the app writes is in `%LOCALAPPDATA%\DreamAirEye`.

## Credits

Thanks to Venti, the original creator of Dream Air Eye Tracking, for the excellent base this work started from, and for allowing
it to be continued.

## License

All rights reserved. Proprietary and confidential. No license is granted to copy, modify or redistribute it.
