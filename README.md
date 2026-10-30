# Heracles XREAL Interface

AAU Medialogy semester project: an AR interface on XREAL glasses for commanding the Heracles robot remotely using hand gestures and speech.

## Current state

- **EyeFeed scene** (`Assets/Scenes/EyeFeed.unity`): shows the XREAL Eye camera feed head-locked in front of the user.
- **Hand tracking**: MediaPipe Hand Landmarker runs on the Eye camera frames (CPU, live-stream mode). It draws 21 landmarks over the feed and detects pinch gestures.
- **Voice commands**: Android's built-in speech recognizer (on-device when available) listens for "up" / "sit" / "down" and flashes a head-locked indicator.
- **Heracles (robot dog) over Bluetooth**: "up" makes Heracles stand (`<S>`), "sit" / "down" makes it sit (`<D>`). The phone / Beam Pro connects to Heracles' HC-06 module; pair it once in Android's Bluetooth settings (PIN usually 1234). The connection state is shown under the voice indicator.
- **HUD** (`XrealHud`): icons on the left for app sound, microphone and hand gestures (white = on, red with a slash = off). At the top centre: Heracles' battery percent, the Bluetooth connection and what Heracles is doing (sits / stands up / stands / sits down). Heracles measures its battery on A8 and sends `<B:72>` / `<A:STANDING>` frames back every 3 s (see HeraclesBrain/CLAUDE.md).

## Key scripts

| File | What it does |
| --- | --- |
| `Assets/Scripts/EyeCameraFeed.cs` | Starts the XREAL Eye RGB camera and displays its YUV frames on a RawImage |
| `Assets/Scripts/EyeHandTracker.cs` | Converts frames to RGB, runs MediaPipe hand landmarks, exposes `Landmarks`, `IsPinching`, `onPinchStart` / `onPinchEnd` |
| `Assets/Resources/EyeYuvToRgb.shader` | GPU YUV → RGB conversion for MediaPipe input |
| `Assets/Scripts/VoiceCommands.cs` | Listens for "up" / "sit" / "down" and shows an indicator; exposes `onUp` / `onDown` / `OnCommand`. Created automatically if not in the scene; press U / S / D to test in the Editor |
| `Assets/Scripts/HeraclesBluetooth.cs` | Connects to Heracles' HC-06 (by name, default "HC-06"), maps voice words to `<S>` / `<D>`, reconnects by itself. Exposes `StandUp()` / `SitDown()` for UI buttons |
| `Assets/Scripts/XrealHud.cs` | Head-locked HUD: status icons on the left, robot battery / connection / activity at the top centre. Created automatically if not in the scene |
| `Assets/Scripts/HudIcons.cs` | Draws the HUD icons (speaker, mic, hand, battery) in code at startup, so no image assets are needed |
| `Assets/Scripts/Editor/VoiceCommandsAndroidManifest.cs` | Adds `RECORD_AUDIO`, `BLUETOOTH_CONNECT` and the speech-service `<queries>` entry to the Android manifest at build time |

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
