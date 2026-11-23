# Heracles XREAL Interface

AAU Medialogy semester project: an AR interface on XREAL glasses for commanding the Heracles robot remotely using hand gestures and speech.

## Current state

- **EyeFeed scene** (`Assets/Scenes/EyeFeed.unity`): shows the XREAL Eye camera feed head-locked in front of the user.
- **Hand tracking**: MediaPipe Hand Landmarker runs on the Eye camera frames (CPU, live-stream mode). It draws 21 landmarks over the feed and detects pinch gestures.
- **Voice commands**: Vosk (offline speech recognition, limited to the command phrases so accents matter less) listens for "stand up" / "get down" / "go forward" / "stop" and flashes a head-locked indicator in testing mode ("testing on" / "testing off"). The English model is downloaded into `Assets/StreamingAssets/vosk-model-en` by the Editor (Tools → Voice → Download Vosk Model); it isn't in Git. "mic off" / "mic on" pause and resume all voice commands (the recognizer keeps listening so "mic on" can be heard); "hand off" / "hand on" stop and start hand tracking. "camera glasses" / "camera heracles" / "camera off" / "camera on" / "switch camera" change what the camera window shows ("camera on" brings back the view from before "camera off").
- **Hand gestures** (`HandGestureCommands`): thumbs up makes Heracles stand, thumbs down makes it sit, a peace sign makes it walk forward and an open palm (fingers up) makes it stop. A click on the glasses' button also sends stop. Hand tracking always uses the glasses' own camera, also when the camera window shows the Heracles camera or is off.
- **Heracles camera**: an OpenMV H7 (a unit of its own, not wired to the robot) sends JPEG frames over UART to an ATOM Matrix, which serves an MJPEG stream on its own Wi-Fi ("OpenMV-Cam", `http://192.168.4.1/`). Connect the phone to that Wi-Fi and say "camera heracles".
- **Heracles (robot dog) over Bluetooth**: "stand up" makes Heracles stand (`<S>`), "get down" makes it sit (`<D>`), "go forward" makes it walk (`<W>`) and "stop" stops the walk (`<X>`). The phone / Beam Pro connects to Heracles' HC-06 module; pair it once in Android's Bluetooth settings (PIN usually 1234). The connection state is shown under the voice indicator.
- **HUD** (`XrealHud`): icons on the left for app sound, microphone, hand gestures and the camera window (white = on, red with a slash = off). At the top centre: Heracles' battery percent, the Bluetooth connection and what Heracles is doing (sits / stands up / stands / sits down). Heracles measures its battery on A8 and sends `<B:72>` / `<A:STANDING>` frames back every 3 s (see HeraclesBrain/CLAUDE.md).

## Key scripts

| File | What it does |
| --- | --- |
| `Assets/Scripts/EyeCameraFeed.cs` | Runs the XREAL Eye camera (always, for hand tracking) and shows the glasses camera, the Heracles camera (OpenMV) or nothing in the camera window |
| `Assets/Scripts/EyeHandTracker.cs` | Converts frames to RGB, runs MediaPipe hand landmarks, exposes `Landmarks`, `IsPinching`, `onPinchStart` / `onPinchEnd` |
| `Assets/Resources/EyeYuvToRgb.shader` | GPU YUV → RGB conversion for MediaPipe input |
| `Assets/Scripts/VoiceCommands.cs` | Listens for the voice commands with Vosk and shows an indicator (testing mode); exposes `onUp` / `onDown` / `OnCommand`. Created automatically if not in the scene; in the Editor press U / D for stand up / get down, M for mic on/off, H for hand on/off, G for testing on/off |
| `Assets/Scripts/HeraclesBluetooth.cs` | Connects to Heracles' HC-06 (by name, default "HC-06"), maps voice words to `<S>` / `<D>`, reconnects by itself. Exposes `StandUp()` / `SitDown()` for UI buttons |
| `Assets/Scripts/XrealHud.cs` | Head-locked HUD: status icons on the left, robot battery / connection / activity at the top centre. Created automatically if not in the scene |
| `Assets/Scripts/HudIcons.cs` | Draws the HUD icons (speaker, mic, hand, battery) in code at startup, so no image assets are needed |
| `Assets/Scripts/HandGestureCommands.cs` | Thumbs up / down → stand / sit, peace sign → walk, open palm or glasses button → stop. Created automatically if not in the scene |
| `Assets/Scripts/MjpegStreamClient.cs` | Reads the ATOM's MJPEG stream on a background thread and reconnects by itself |
| `Assets/Scripts/Editor/VoiceCommandsAndroidManifest.cs` | Adds `RECORD_AUDIO`, `BLUETOOTH_CONNECT` and the speech-service `<queries>` entry to the Android manifest at build time |

## Changing the HUD's position and size

The HUD is the `XrealHud` component on the **Heracles Systems** object in `Assets/Scenes/EyeFeed.unity`. Select it and change these fields in the Inspector:

| Field | What it does | Default |
|---|---|---|
| `Distance` | How far in front of the eyes the HUD floats (meters). Further away = the HUD looks smaller and the edges come closer to the middle | 2.5 (scene) |
| `Side Margin` | Gap between the left icons and the left edge of the view, as a fraction of the view width. **Smaller = icons further out (wider HUD)** | 0.035 |
| `Top Margin` | Gap between the robot status row (battery, Bluetooth, activity) and the top edge, as a fraction of the view height. **Smaller = higher up** | 0.035 |
| `Icons Raise` | Moves the left icons up (positive) or down (negative), as a fraction of the view height. 0 = centred vertically | 0.05 |
| `Hud Scale` | Size of the whole HUD (icons and text). 1 = normal, 1.2 = 20 % bigger | 1 |
| `Icon Size` / `Font Size` | Base size of the icons and the status text, in millimeters as seen at 2 m | 60 / 32 (scene) |
| `Vertical Fov Override` | The glasses' vertical field of view in degrees, used to find the edges of the view. 0 = read it from the camera | 0 |

Tips:
- Everything except `Icon Size` and `Font Size` updates live: press Play (or run on the glasses), adjust the fields and watch the HUD move. Unity forgets changes made in Play mode when you stop, so write the values down (or right-click the component → Copy Component, stop, then Paste Component Values).
- `Icon Size` and `Font Size` are only read when the HUD is built at startup; use `Hud Scale` to try sizes live.
- Margins below about 0.02 can put the HUD where the glasses' image is blurry or cut off at the edges.
- The values saved in the scene win over the defaults in `XrealHud.cs`. If the HUD isn't in the scene, it is created at startup with the code defaults.
- The camera window has its own position and size: see `CornerWindow` (placement, `Width Of View`, `Distance`, `Margin`) on the Canvas object.

## Setup

- **Unity** 6000.6.2f1 (Unity 6.6), Android build target, IL2CPP, ARM64
- **XREAL SDK for Unity** 3.1.0: not included in the repo (the file is too large for GitHub). Download it from https://developer.xreal.com/download/ and place it at `Packages/com.xreal.xr.tar.gz` **before** opening the project.
- **MediaPipe Unity Plugin** 0.16.3 (homuler), embedded in `Packages/com.github.homuler.mediapipe`
- **Hardware**: XREAL One series glasses + XREAL Eye, Samsung Galaxy S25 Ultra

Open the project folder in Unity Hub, switch the platform to Android if asked, open `Assets/Scenes/EyeFeed.unity` and use Build And Run.

## Notes

- The hand model is `Assets/StreamingAssets/hand_landmarker.bytes`.
- `Assets/MediaPipeUnity/Samples/Common/Scripts/GraphRunner.cs` is patched for Unity 6.6, where `GetInstanceID()` is obsolete.
- `Assets/Plugins/Android/libc++_shared.so` (ARM64) is required by MediaPipe on Android.
